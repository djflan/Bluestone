using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Bluestone.Application.Plugins;
using Bluestone.Desktop.Controls;
using Bluestone.Desktop.Services;
using Bluestone.Desktop.Theme;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Sequencing;
using Bluestone.Presentation;

namespace Bluestone.Desktop.Views;

public partial class MainWindow : Window
{
    private const int DeferredCapsKeyLimit = 64;
    private readonly DispatcherTimer _frameTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer _autosaveTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly DispatcherTimer _panicFlashTimer = new();
    private MainViewModel? _viewModel;
    private double _minimumSupportedWindowWidth;
    private bool _transportPaneCollapsePending;
    private ClipId? _renamingClip;
    private bool _closeConfirmed;
    private bool _syncingScroll;
    private readonly Dictionary<WorkspaceView, ViewWindow> _detached = [];
    private uint? _rawInputTime;
    private Task<bool?>? _capsRead;
    private uint? _lastCapsTimestamp;
    private CapsLockObservationKind _capsReadKind;
    private CapsLockReadRequest? _pendingCapsEvent;
    private CapsLockReadRequest? _pendingCapsSnapshot;
    private bool _discardCapsRead;
    private bool _capsReadClosed;
    private bool _reportedCapsReadFailure;
    private bool _reportedCapsOverlap;
    private readonly List<DeferredCapsKey> _deferredCapsKeys = [];
    private readonly HashSet<PhysicalKey> _suppressedCapsKeys = [];
    private readonly HashSet<PhysicalKey> _capsPhysicalKeysDown = [];
    private IInputElement? _deferredCapsFocus;
    private Project? _deferredCapsProject;
    private TrackId? _deferredCapsTarget;
    private bool _capsReadTimedOut;
    private bool _capsReadBypassed;
    private bool _capsKeyBufferBlocked;
    private bool _applyingCapsRead;
    private bool _replayingCapsKeys;

    public MainWindow()
    {
        InitializeComponent();
        _panicFlashTimer.Tick += (_, _) =>
        {
            _panicFlashTimer.Stop();
            PanicLamp.IsLit = false;
        };
    }

    /// <summary>
    /// Whether the macOS menu bar carries the menu and its shortcuts. Otherwise the window shows its own menu and binds
    /// the shortcuts itself, as on Windows and Linux. Set before <see cref="Attach"/>.
    /// </summary>
    internal bool UseNativeMenuBar { get; init; } = OperatingSystem.IsMacOS();

    internal Func<bool?> CapsLockReader { get; init; } = SystemCapsLock.Read;

    internal bool CapsLockReaderMayBlock { get; init; } = OperatingSystem.IsLinux();

    /// <summary>
    /// Whether frames poll Caps Lock while the window is active. Avalonia's macOS backend raises no key event for Caps Lock
    /// (it arrives as a modifier change), so the state is polled there.
    /// </summary>
    internal bool PollCapsLock { get; init; } = OperatingSystem.IsMacOS();

    /// <summary>Overrides whether the window counts as active for Caps Lock polling.</summary>
    internal Func<bool>? IsActiveReader { get; init; }

    internal Func<uint>? InputTimestampReader { get; init; }

    internal bool HasPendingCapsLockRead => _capsRead is not null;

    public void Attach(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        _minimumSupportedWindowWidth = MinWidth;
        DataContext = viewModel;

        UpdateEditorHeaderStyle();
        Glow.Changed += OnGlowChanged;
        Closed += (_, _) => Glow.Changed -= OnGlowChanged;
        if (viewModel.Keyboard is { } keyboard)
        {
            keyboard.InputTimestampSource = CurrentInputTime;
            keyboard.PropertyChanged += OnKeyboardTimelineChanged;
            var manager = RawInputAccess.Manager();
            var before = RawInputAccess.PreProcess(manager).Subscribe(new RawInputObserver(OnRawInput));
            var after = RawInputAccess.PostProcess(manager).Subscribe(new RawInputObserver(_ => _rawInputTime = null));
            Closed += (_, _) =>
            {
                before.Dispose();
                after.Dispose();
                keyboard.PropertyChanged -= OnKeyboardTimelineChanged;
                keyboard.InputTimestampSource = null;
                _capsReadClosed = true;
                _pendingCapsEvent = null;
                _pendingCapsSnapshot = null;
                _deferredCapsKeys.Clear();
                _suppressedCapsKeys.Clear();
                _capsPhysicalKeysDown.Clear();
            };
        }

        _frameTimer.Tick += (_, _) => OnFrame();
        _frameTimer.Start();
        _autosaveTimer.Tick += async (_, _) => await viewModel.AutosaveAsync();
        _autosaveTimer.Start();

        InspectorContent.Attach(viewModel);
        AttachSettings(viewModel);
        Ruler.SeekRequested += (_, tick) => viewModel.SeekTo(tick);
        Ruler.LoopRangeRequested += (_, request) => viewModel.Loop.SetRange(request.Range, request.Enable, request.Label);
        Ruler.LoopToggleRequested += (_, _) => viewModel.Loop.ToggleCommand.Execute(null);
        Ruler.LoopNudgeRequested += (_, ticks) => viewModel.Loop.Nudge(ticks);
        Timeline.LaneClicked += (_, click) =>
        {
            viewModel.Arrangement.ClearSelection();
            OnLaneClicked(click.Lane, click.Modifiers);
        };
        Timeline.ClipPressed += (_, press) => OnClipPressed(press.Lane, press.Clip, press.Modifiers);
        Timeline.ClipDoubleClicked += (_, open) => OpenInPianoRoll(open.Lane, open.Clip);
        Timeline.ClipNameDoubleClicked += (_, clip) => BeginClipRename(clip);
        // Clicking elsewhere commits, and leaves focus where the user clicked.
        ClipNameBox.LostFocus += (_, _) => EndClipRename(commit: true, refocus: false);
        Timeline.PropertyChanged += (_, e) =>
        {
            if (e.Property == Controls.TimelineView.ProjectProperty || e.Property == Controls.TimelineView.PixelsPerQuarterProperty
                || e.Property == Controls.TimelineView.ExpandedTracksProperty || e.Property == Controls.TimelineView.VisibleLeftProperty
                || e.Property == Controls.TimelineView.VisibleWidthProperty)
            {
                PlaceClipNameBox();
            }
        };
        Timeline.EmptyDoubleClicked += (_, at) =>
        {
            if (at.Lane < viewModel.Tracks.Count && viewModel.Arrangement.CreateClip(viewModel.Tracks[at.Lane].Id, at.Tick) is { } clip)
            {
                OpenInPianoRoll(at.Lane, clip);
            }
        };
        Timeline.ClipsDragged += (_, drag) => viewModel.Arrangement.MoveSelection(drag.DeltaTicks, drag.LaneDelta, drag.Copy);
        Timeline.ClipResized += (_, resize) => viewModel.Arrangement.ResizeClip(resize.Clip, resize.Start, resize.End);
        Timeline.ClipLoopExtended += (_, extend) => viewModel.ClipLoop.ExtendLooping(extend.Clip, extend.End);
        Timeline.ClipLoopLengthChanged += (_, change) => viewModel.ClipLoop.SetLoopLength(change.Clip, change.Length);
        Timeline.AutomationEdited += (_, edit) =>
        {
            if (edit.Lane < viewModel.Tracks.Count)
            {
                viewModel.SetAutomationPoints(viewModel.Tracks[edit.Lane].Id, edit.Automation, edit.Label, edit.Points);
            }
        };
        viewModel.Arrangement.Changed += (_, _) => Timeline.SelectedClips = viewModel.Arrangement.SelectedClips.ToHashSet();
        TimelineScroller.ScrollChanged += (_, _) => SyncTimelineViewport();
        TimelineScroller.SizeChanged += (_, _) => SyncTimelineViewport();
        TrackHeaderScroller.AddHandler(PointerWheelChangedEvent, OnTrackHeaderWheel, RoutingStrategies.Tunnel);
        viewModel.SelectedTracks.CollectionChanged += (_, _) => SyncSelectedLanes();
        viewModel.Tracks.CollectionChanged += (_, _) => SyncSelectedLanes();
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.Workspace.Inspector.PropertyChanged += (_, _) => UpdateTransportLayout();
        viewModel.Workspace.Browser.PropertyChanged += (_, _) => UpdateTransportLayout();
        // Flash immediately when motion is enabled; otherwise hold lit for the same interval.
        viewModel.Panicked += (_, _) =>
        {
            _panicFlashTimer.Stop();
            PanicLamp.IsLit = true;
            if (LedMotion.Fades)
            {
                PanicLamp.IsLit = false;
            }
            else
            {
                _panicFlashTimer.Interval = PanicLamp.FadeDuration;
                _panicFlashTimer.Start();
            }
        };
        SizeChanged += (_, _) => UpdateTransportLayout();
        AddHandler(KeyDownEvent, OnShortcutKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyboardKeyUp, RoutingStrategies.Tunnel);
        Activated += (_, _) => ObserveCapsLock();
        Deactivated += (_, _) =>
        {
            viewModel.Keyboard?.ReleaseAll();
            DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied because focus changed.");
            _suppressedCapsKeys.Clear();
            _capsPhysicalKeysDown.Clear();
        };
        ObserveCapsLock();
        viewModel.MonitorEntries.CollectionChanged += (_, _) =>
        {
            if (viewModel.MonitorEntries.Count > 0 && MonitorList.IsVisible)
            {
                MonitorList.ScrollIntoView(viewModel.MonitorEntries.Count - 1);
            }
        };
        AttachNavigation(viewModel);
        AttachEditorKeys(viewModel);

        AttachPianoRoll(viewModel);
        AttachEventList(viewModel);
        AttachWorkspace(viewModel);
        ApplyEditorVisibility();
        UpdateTransportLayout();

        TempoBox.LostFocus += (_, _) => viewModel.CommitTempo(TempoBox.Text ?? string.Empty);
        MeterBox.LostFocus += (_, _) => viewModel.CommitMeter(MeterBox.Text ?? string.Empty);
        LoopStartBox.LostFocus += (_, _) => CommitLoopField(LoopStartBox, viewModel.Loop.StartText, viewModel.Loop.CommitStart);
        LoopLengthBox.LostFocus += (_, _) => CommitLoopField(LoopLengthBox, viewModel.Loop.LengthText, viewModel.Loop.CommitLength);
        var popovers = new (Control Anchor, Flyout Flyout)[]
        {
            (TempoMeterButton, TempoMeterButton.Flyout as Flyout ?? throw new InvalidOperationException("The tempo flyout is unavailable.")),
            (LoopChip, AttachedPopover(LoopChip)),
            (CountInButton, AttachedPopover(CountInButton)),
            (ComputerKeyboardButton, AttachedPopover(ComputerKeyboardButton)),
        };
        foreach (var (anchor, flyout) in popovers)
        {
            flyout.Popup.AddHandler(KeyDownEvent, OnShortcutKeyDown, RoutingStrategies.Tunnel);
            flyout.Opened += UpdatePlacement;
            anchor.LayoutUpdated += UpdatePlacement;

            void UpdatePlacement(object? sender, EventArgs e)
            {
                if (!flyout.IsOpen)
                {
                    return;
                }

                // Track the window-relative anchor; the centered unit moves without changing anchor-local bounds.
                if (anchor.TranslatePoint(default, this) is not { } origin)
                {
                    return;
                }

                flyout.Popup.PlacementTarget = this;
                flyout.Popup.PlacementRect = new Rect(origin, anchor.Bounds.Size);
            }
        }

        AttachLampPopover(LoopChip, LoopButton, () => LoopStartBox);
        AttachLampPopover(CountInButton, CountInButton, () => CountInBarsList.ContainerFromIndex(Math.Max(0, CountInBarsList.SelectedIndex)));
        AttachLampPopover(ComputerKeyboardButton, ComputerKeyboardButton, () => KeysReadout.GetVisualDescendants().OfType<Button>().FirstOrDefault());
        CountInBarsList.Tapped += (_, _) => AttachedPopover(CountInButton).Hide();
        CountInBarsList.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
            {
                var index = Math.Max(0, CountInBarsList.SelectedIndex);
                var row = index / 4;
                var column = index % 4;
                (row, column) = e.Key switch
                {
                    Key.Up => (Math.Max(0, row - 1), column),
                    Key.Down => (Math.Min(3, row + 1), column),
                    Key.Left => (row, Math.Max(0, column - 1)),
                    _ => (row, Math.Min(3, column + 1)),
                };
                var nextIndex = row * 4 + column;
                CountInBarsList.SelectedIndex = nextIndex;
                CountInBarsList.ContainerFromIndex(nextIndex)?.Focus(NavigationMethod.Directional);
                e.Handled = true;
                return;
            }

            if (e.Key is Key.Return or Key.Enter or Key.Space)
            {
                AttachedPopover(CountInButton).Hide();
                CountInButton.Focus(NavigationMethod.Tab);
                e.Handled = true;
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        var command = CommandModifier;
        var nativeMenuBar = UseNativeMenuBar;
        AppMenu.Install(this, viewModel, command, nativeMenuBar);
        AddKeyBindings(viewModel, command, skipMenuGestures: nativeMenuBar);
        Closing += OnClosing;

        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => HideDropFeedback());
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private bool _tempoMeterFromKeyboard;

    private static Flyout AttachedPopover(Control anchor) => FlyoutBase.GetAttachedFlyout(anchor) as Flyout
        ?? throw new InvalidOperationException($"The right-click popover for {anchor.Name} is unavailable.");

    /// <summary>
    /// Right-click on a transport lamp (or Shift+F10 / the menu key while it has focus) opens its popover. Opened from
    /// the keyboard, focus moves into the popover and returns to <paramref name="lamp"/> when it closes.
    /// </summary>
    private static void AttachLampPopover(Control anchor, Control lamp, Func<Control?> firstField)
    {
        var flyout = AttachedPopover(anchor);
        var fromKeyboard = false;
        void Open(bool keyboard)
        {
            if (flyout.IsOpen)
            {
                return;
            }

            fromKeyboard = keyboard;
            FlyoutBase.ShowAttachedFlyout(anchor);
        }

        anchor.ContextRequested += (_, e) =>
        {
            Open(!e.TryGetPosition(null, out Point _));
            e.Handled = true;
        };
        lamp.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Apps || (e.Key == Key.F10 && e.KeyModifiers == KeyModifiers.Shift))
            {
                Open(keyboard: true);
                e.Handled = true;
            }
        };
        flyout.Opened += (_, _) =>
        {
            if (fromKeyboard)
            {
                Dispatcher.UIThread.Post(() => firstField()?.Focus(NavigationMethod.Tab), DispatcherPriority.Input);
            }
        };
        flyout.Closed += (_, _) =>
        {
            if (fromKeyboard)
            {
                fromKeyboard = false;
                if (lamp.IsEffectivelyVisible)
                {
                    lamp.Focus(NavigationMethod.Tab);
                }
            }
        };
    }

    private void OnTempoMeterFlyoutOpened(object? sender, EventArgs e)
    {
        _tempoMeterFromKeyboard = TempoMeterButton.Classes.Contains(":focus-visible");
        TempoBox.Focus(_tempoMeterFromKeyboard ? NavigationMethod.Tab : NavigationMethod.Pointer);
    }

    private void OnTempoMeterFlyoutClosed(object? sender, EventArgs e)
    {
        if (_tempoMeterFromKeyboard)
        {
            _tempoMeterFromKeyboard = false;
            if (TempoMeterButton.IsEffectivelyVisible)
            {
                TempoMeterButton.Focus(NavigationMethod.Tab);
            }
        }
    }

    private void UpdateTransportLayout()
    {
        var viewModel = _viewModel;
        if (viewModel is null)
        {
            return;
        }

        if (Bounds.Width > 0 && Bounds.Width < _minimumSupportedWindowWidth && !_transportPaneCollapsePending)
        {
            Action? collapsePane = viewModel.IsInspectorVisible
                ? () => viewModel.Workspace.Inspector.CollapseCommand.Execute(null)
                : viewModel.Workspace.Browser.IsDocked
                    ? () => viewModel.Workspace.Browser.CollapseCommand.Execute(null)
                    : null;
            if (collapsePane is not null)
            {
                _transportPaneCollapsePending = true;
                collapsePane();
                Dispatcher.UIThread.Post(() =>
                {
                    _transportPaneCollapsePending = false;
                    UpdateTransportLayout();
                }, DispatcherPriority.Background);
                return;
            }
        }

        var compact = Bounds.Width < 1280;
        var beats = Math.Clamp(viewModel.TransportBeatCount, 1, 16);
        var widthKey = compact
            ? beats <= 8 ? "Width.TransportCounter.Compact"
                : beats <= 12 ? "Width.TransportCounter.CompactMid"
                : "Width.TransportCounter.CompactWide"
            : beats <= 8 ? "Width.TransportCounter.Normal"
                : "Width.TransportCounter.NormalWide";
        var application = Avalonia.Application.Current
            ?? throw new InvalidOperationException("Application resources are unavailable.");
        var counterWidth = (double)application.FindResource(widthKey)!;

        TransportCounter.Width = counterWidth;
        SetClass(TransportBar, "compact", compact);
        SetClass(TransportBar, "countingIn", viewModel.IsCountingIn);
    }

    private static void SetClass(Control control, string name, bool enabled)
    {
        if (enabled)
        {
            if (!control.Classes.Contains(name))
            {
                control.Classes.Add(name);
            }
        }
        else
        {
            control.Classes.Remove(name);
        }
    }

    /// <summary>
    /// Connects the semantic workspace (ADR 0036): the detail region's height, windows for detached views, the displays the
    /// layout is restored onto, and the local layout itself, which is restored now and saved when the window closes.
    /// </summary>
    private void AttachWorkspace(MainViewModel vm)
    {
        vm.Screens = () => CurrentScreens();
        vm.RememberWindowBounds = () => RememberBounds(vm.Workspace);
        vm.Workspace.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WorkspaceViewModel.DetailExtent))
            {
                ApplyEditorVisibility();
            }
        };
        vm.Workspace.LayoutChanged += (_, _) => SyncDetachedWindows();
        vm.Workspace.FrontRequested += (_, view) =>
        {
            if (_detached.TryGetValue(view, out var window))
            {
                window.Activate();
            }
        };
        MainArea.SizeChanged += (_, _) =>
        {
            DetailHandle.MaximumExtent = Math.Max(WorkspaceViewModel.MinimumDetailExtent, MainArea.Bounds.Height - 200);

            // The row shows the saved extent clamped to the new height; the saved extent itself is kept for a taller window.
            ApplyEditorVisibility();
        };
        vm.RestoreLayout();
        RestoreBounds(vm.Workspace);
        SyncDetachedWindows();

        // Opening another project restores its layout: the windows go where that layout has them, not where they were.
        vm.Workspace.LayoutRestored += (_, _) => OnLayoutRestored(vm.Workspace);
        if (Screens is { } screens)
        {
            // A monitor plugged back in brings back the detached windows that were waiting for it.
            screens.Changed += OnScreensChanged;
            Closed += (_, _) => screens.Changed -= OnScreensChanged;
        }
    }

    /// <summary>
    /// Puts the main window and the detached windows where a layout restored after startup has them. A window whose layout has
    /// no bounds reachable on the attached displays stays where it is.
    /// </summary>
    private void OnLayoutRestored(WorkspaceViewModel workspace)
    {
        RestoreBounds(workspace);
        SyncDetachedWindows();
        var screens = CurrentScreens();
        foreach (var (view, window) in _detached)
        {
            Place(window, view, screens);
        }
    }

    private void OnScreensChanged(object? sender, EventArgs e) => _viewModel?.Workspace.ReattachAwaitingViews(CurrentScreens());

    /// <summary>The working areas of the attached displays, in the units windows are positioned in.</summary>
    private List<ScreenArea> CurrentScreens() =>
        Screens?.All.Select(s => new ScreenArea(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height, DesktopScalingOf(s))).ToList() ?? [];

    /// <summary>
    /// Desktop units (what window positions and display areas are in) per device-independent pixel on <paramref name="screen"/>.
    /// Windows and Linux position windows in physical pixels, so it is the display's scaling; macOS positions them in points,
    /// the same as device-independent pixels, on every display (Avalonia.Native's desktop scaling is always 1).
    /// </summary>
    private static double DesktopScalingOf(Avalonia.Platform.Screen screen) => OperatingSystem.IsMacOS() ? 1 : screen.Scaling;

    /// <summary>A window's bounds in desktop units, its size included, as they are saved.</summary>
    private static WindowBounds BoundsOf(Window window) =>
        LayoutRecovery.Capture(window.Position.X, window.Position.Y, window.Bounds.Width, window.Bounds.Height, window.DesktopScaling);

    /// <summary>Puts the main window where it was on this display setup, if that is still on a display; never off-screen.</summary>
    private void RestoreBounds(WorkspaceViewModel workspace)
    {
        var screens = CurrentScreens();
        if (screens.Count == 0 || LayoutRecovery.Restore(workspace.MainWindowBounds, screens) is not { } bounds)
        {
            return;
        }

        var (width, height) = LayoutRecovery.WindowSize(bounds, screens);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint((int)bounds.X, (int)bounds.Y);
        Width = Math.Max(MinWidth, width);
        Height = Math.Max(MinHeight, height);
    }

    /// <summary>Records the main window's and detached windows' bounds under the current display setup, for windows in their normal state.</summary>
    private void RememberBounds(WorkspaceViewModel workspace)
    {
        var screens = CurrentScreens();
        if (screens.Count == 0)
        {
            return;
        }

        var signature = DisplayConfiguration.Signature(screens);
        if (WindowState == WindowState.Normal)
        {
            workspace.MainWindowBounds = workspace.MainWindowBounds.SetItem(signature, BoundsOf(this));
        }

        foreach (var (view, window) in _detached.Where(p => p.Value.WindowState == WindowState.Normal))
        {
            view.RememberBounds(signature, BoundsOf(window));
        }
    }

    /// <summary>Opens a window for each view that is now detached, and closes the windows of views that no longer are.</summary>
    private void SyncDetachedWindows()
    {
        if (_viewModel is not { } vm)
        {
            return;
        }

        foreach (var (view, window) in _detached.Where(p => !p.Key.IsDetached || !vm.Workspace.Views.Contains(p.Key)).ToList())
        {
            _detached.Remove(view);
            window.CloseFromLayout();
        }

        if (!IsVisible && !IsLoaded)
        {
            // Opened once the main window is shown.
            Opened -= OnOpenedSyncWindows;
            Opened += OnOpenedSyncWindows;
            return;
        }

        var screens = CurrentScreens();
        foreach (var view in vm.Workspace.Views.Where(v => v.IsDetached && !_detached.ContainsKey(v)).ToList())
        {
            Control body = view.Kind switch
            {
                WorkspaceViewKind.Browser => new BrowserView { DataContext = vm.Browser },
                WorkspaceViewKind.Mixer => new MixerConsoleView { DataContext = vm.MixerConsole },
                _ => new DeviceViewControl { DataContext = view.DeviceView },
            };
            var window = new ViewWindow(view, ViewWindow.Frame(view, body));
            // The main window's key bindings are not on a detached window's key route; undo and redo must still work there.
            window.KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Z, CommandModifier), Command = InWorkspace(vm.UndoCommand) });
            window.KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.Z, CommandModifier | KeyModifiers.Shift), Command = InWorkspace(vm.RedoCommand) });
            if (!Place(window, view, screens))
            {
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }

            window.Closing += (_, _) =>
            {
                // A window closed while another layout is restored shows the replaced layout, which was saved already.
                // A minimized or maximized window's bounds are not where it goes when restored, so they are not kept.
                if (!vm.Workspace.IsRestoring && window.WindowState == WindowState.Normal && CurrentScreens() is { Count: > 0 } now)
                {
                    view.RememberBounds(DisplayConfiguration.Signature(now), BoundsOf(window));
                }
            };
            _detached[view] = window;
            window.Show(this);
        }
    }

    /// <summary>Puts <paramref name="window"/> where <paramref name="view"/>'s saved bounds are on <paramref name="screens"/>, if any are.</summary>
    private static bool Place(ViewWindow window, WorkspaceView view, List<ScreenArea> screens)
    {
        if (screens.Count == 0 || LayoutRecovery.Restore(view.DetachedBounds, screens) is not { } bounds)
        {
            return false;
        }

        var (width, height) = LayoutRecovery.WindowSize(bounds, screens);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new PixelPoint((int)bounds.X, (int)bounds.Y);
        window.Width = width;
        window.Height = height;
        return true;
    }

    private void OnOpenedSyncWindows(object? sender, EventArgs e)
    {
        Opened -= OnOpenedSyncWindows;
        SyncDetachedWindows();
    }

    /// <summary>True while the lower pane (an editor, or its toolbar) has keyboard focus.</summary>
    internal bool IsEditorFocused => PianoRoll.IsFocused || EditorPane.IsKeyboardFocusWithin || EditorHeader.IsKeyboardFocusWithin;

    /// <summary>True while a note editor is on screen, so Cut and Paste have somewhere to act.</summary>
    private bool IsEditorShowing => _viewModel is { IsEditorVisible: true, LowerPane: LowerPane.PianoRoll or LowerPane.EventList };

    private void AttachPianoRoll(MainViewModel vm)
    {
        PianoRoll.Editor = vm.Editor;
        PianoRoll.SeekRequested += (_, tick) => vm.SeekTo(tick);
        PianoRoll.ScrollStateChanged += (_, _) => SyncPianoRollScrollBars();
        PianoRollHorizontal.ValueChanged += (_, e) =>
        {
            if (!_syncingScroll)
            {
                PianoRoll.ScrollX = e.NewValue;
            }
        };
        PianoRollVertical.ValueChanged += (_, e) =>
        {
            if (!_syncingScroll)
            {
                PianoRoll.ScrollY = e.NewValue;
            }
        };
        PianoRoll.AddHandler(InputElement.PointerTouchPadGestureMagnifyEvent, (_, e) =>
        {
            PianoRoll.ZoomAround(e.GetPosition(PianoRoll).X - Controls.PianoRollView.KeyboardWidth, 1 + e.Delta.X);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void AttachEventList(MainViewModel vm) =>
        EventListBox.SelectionChanged += (_, _) => vm.EventList.OnRowsSelected();

    private void SyncPianoRollScrollBars()
    {
        _syncingScroll = true;
        try
        {
            PianoRollHorizontal.Maximum = Math.Max(0, PianoRoll.ExtentWidth - PianoRoll.GridWidth);
            PianoRollHorizontal.ViewportSize = PianoRoll.GridWidth;
            PianoRollHorizontal.Value = PianoRoll.ScrollX;
            PianoRollVertical.Maximum = Math.Max(0, PianoRoll.ExtentHeight - PianoRoll.GridHeight);
            PianoRollVertical.ViewportSize = PianoRoll.GridHeight;
            PianoRollVertical.Value = PianoRoll.ScrollY;
        }
        finally
        {
            _syncingScroll = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsEditorVisible))
        {
            ApplyEditorVisibility();
        }

        if (e.PropertyName is nameof(MainViewModel.TransportBeatCount) or nameof(MainViewModel.IsCountingIn))
        {
            UpdateTransportLayout();
        }
    }

    /// <summary>Sizes the detail region from the workspace, or collapses it to its tab strip.</summary>
    private void ApplyEditorVisibility()
    {
        if (_viewModel is null)
        {
            return;
        }

        var row = MainArea.RowDefinitions[3];
        var limit = MainArea.Bounds.Height > 0 ? Math.Max(WorkspaceViewModel.MinimumDetailExtent, MainArea.Bounds.Height - 200) : double.PositiveInfinity;
        row.Height = new GridLength(_viewModel.IsEditorVisible ? Math.Min(_viewModel.Workspace.DetailExtent, limit) : 0);
    }

    /// <summary>The platform's command key: Cmd on macOS, Ctrl elsewhere.</summary>
    private static KeyModifiers CommandModifier =>
        Avalonia.Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;

    /// <summary>Selects a track from its lane, with the same modifiers as the track list.</summary>
    private void OnLaneClicked(int lane, KeyModifiers modifiers)
    {
        if (_viewModel is not { } vm || lane >= vm.Tracks.Count)
        {
            return;
        }

        var track = vm.Tracks[lane];
        if (modifiers.HasFlag(CommandModifier))
        {
            if (!vm.SelectedTracks.Remove(track))
            {
                vm.SelectedTracks.Add(track);
            }
        }
        else if (modifiers.HasFlag(KeyModifiers.Shift) && vm.SelectedTrack is { } anchor)
        {
            var (from, to) = (vm.Tracks.IndexOf(anchor), lane);
            foreach (var t in vm.Tracks.Skip(Math.Min(from, to)).Take(Math.Abs(to - from) + 1).Where(t => !vm.SelectedTracks.Contains(t)).ToList())
            {
                vm.SelectedTracks.Add(t);
            }
        }
        else
        {
            vm.Select(track);
        }
    }

    /// <summary>Selects a clip from the arrangement, with the same modifiers as the track list, and its track.</summary>
    private void OnClipPressed(int lane, ClipId clip, KeyModifiers modifiers)
    {
        if (_viewModel is not { } vm || lane >= vm.Tracks.Count)
        {
            return;
        }

        // The track first: changing the track selection drops selected clips on other tracks. Pressing
        // a clip that is already selected keeps the selection, so clips on several tracks move together.
        var track = vm.Tracks[lane];
        var arrangement = vm.Arrangement;
        var plain = modifiers is KeyModifiers.None or KeyModifiers.Alt;
        if (plain && !arrangement.SelectedClips.Contains(clip))
        {
            if (vm.SelectedTracks.Count != 1 || vm.SelectedTrack != track)
            {
                vm.Select(track);
            }
        }
        else if (!vm.SelectedTracks.Contains(track))
        {
            vm.SelectedTracks.Add(track);
        }

        if (modifiers.HasFlag(CommandModifier))
        {
            arrangement.SelectClip(clip, Presentation.SelectionMode.Toggle);
        }
        else if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            arrangement.SelectClip(clip, Presentation.SelectionMode.Add);
        }
        else if (!arrangement.SelectedClips.Contains(clip))
        {
            // Pressing a selected clip keeps the selection, so several clips can be dragged together.
            arrangement.SelectClip(clip);
        }

        if (arrangement.SelectedClips.Contains(clip))
        {
            vm.Editor.EditClip(clip);
        }
    }

    private void OpenInPianoRoll(int lane, ClipId? clip = null)
    {
        if (_viewModel is not { } vm || lane >= vm.Tracks.Count)
        {
            return;
        }

        vm.Select(vm.Tracks[lane]);
        if (clip is { } id)
        {
            vm.Editor.EditClip(id);
        }

        vm.LowerPane = LowerPane.PianoRoll;
        vm.IsEditorVisible = true;
        Dispatcher.UIThread.Post(() => PianoRoll.Focus(), DispatcherPriority.Background);
    }

    /// <summary>The first dropped file Bluestone can open, as a local path.</summary>
    private static string? DroppedFile(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?
            .Select(item => item.TryGetLocalPath())
            .FirstOrDefault(path => path is not null && MainViewModel.CanOpenFile(path));

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        HideDropFeedback();
        if (ChainDrag.From(e) is { } drag)
        {
            e.DragEffects = DragDropEffects.None;
            if (drag.Definition is { } definition && DeviceDropTarget(e) is { } target)
            {
                e.DragEffects = DragDropEffects.Copy;
                DeviceDropText.Text = target.Track is { } track
                    ? $"Replace devices on {track.Name} with {definition.Name}"
                    : $"New track with {definition.Name}";
                DeviceDropOverlay.Margin = new Thickness(0, target.Top, 0, 0);
                DeviceDropOverlay.Height = target.Height;
                DeviceDropOverlay.IsVisible = true;
            }

            e.Handled = true;
            return;
        }

        var path = DroppedFile(e);
        e.DragEffects = path is null ? DragDropEffects.None : DragDropEffects.Copy;
        DropOverlay.IsVisible = path is not null;
        if (path is not null)
        {
            var isProject = path.EndsWith(".bluestone", StringComparison.OrdinalIgnoreCase);
            DropText.Text = isProject ? "Drop to open project" : "Drop to import MIDI file";
            DropDetail.Text = System.IO.Path.GetFileName(path);
        }

        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        HideDropFeedback();
        e.Handled = true;
        if (ChainDrag.From(e) is { } drag)
        {
            e.DragEffects = DragDropEffects.None;
            if (_viewModel is { } vm && drag.Definition is { } definition && DeviceDropTarget(e) is { } target)
            {
                e.DragEffects = DragDropEffects.Copy;
                var track = target.Track?.Id;
                // Leave the native drag session before rebuilding the Browser or starting a plugin.
                Dispatcher.UIThread.Post(async () => await vm.DropDeviceAsync(definition, track));
            }

            return;
        }

        if (_viewModel is not null && DroppedFile(e) is { } path)
        {
            Activate();
            await _viewModel.OpenFileAsync(path);
        }
    }

    private (TrackViewModel? Track, double Top, double Height)? DeviceDropTarget(DragEventArgs e)
    {
        if (_viewModel is not { } vm || !new Rect(TrackDropArea.Bounds.Size).Contains(e.GetPosition(TrackDropArea)))
        {
            return null;
        }

        var y = e.GetPosition(TrackDropArea).Y + TimelineScroller.Offset.Y;
        var top = 0d;
        foreach (var track in vm.Tracks)
        {
            if (track.RowHeight > 0 && y >= top && y < top + track.RowHeight)
            {
                var visibleTop = Math.Max(0, top - TimelineScroller.Offset.Y);
                var visibleBottom = Math.Min(TrackDropArea.Bounds.Height, top + track.RowHeight - TimelineScroller.Offset.Y);
                return (track, visibleTop, Math.Max(0, visibleBottom - visibleTop));
            }

            top += track.RowHeight;
        }

        var blankTop = Math.Max(0, top - TimelineScroller.Offset.Y);
        return (null, blankTop, Math.Max(0, TrackDropArea.Bounds.Height - blankTop));
    }

    private void HideDropFeedback()
    {
        DropOverlay.IsVisible = false;
        DeviceDropOverlay.IsVisible = false;
    }

    private void OnTrackHeaderWheel(object? sender, PointerWheelEventArgs e)
    {
        TimelineScroller.Offset = new Vector(TimelineScroller.Offset.X, Math.Max(0, TimelineScroller.Offset.Y - (e.Delta.Y * 40)));
        e.Handled = true;
    }

    // Commits a loop field when its text changed; a field left as it was (or emptied) changes nothing.
    private static void CommitLoopField(TextBox box, string shown, Func<string, bool> commit)
    {
        var text = box.Text?.Trim() ?? string.Empty;
        if (text.Length == 0 || text == shown)
        {
            box.Text = shown;
            return;
        }

        if (!commit(text))
        {
            box.Text = shown;
        }
    }

    private void OnFrame()
    {
        if (_viewModel is not { } vm)
        {
            return;
        }

        vm.OnFrame();
        PollCapsLockState();
        if (vm.Workspace.Mixer.IsDetached
            || (vm.IsEditorVisible && vm.LowerPane == LowerPane.Mixer && vm.Workspace.Mixer.IsDocked))
        {
            vm.MixerConsole.RefreshMeters(System.Diagnostics.Stopwatch.GetTimestamp());
        }

        var tick = vm.PlayheadTick;
        Playhead.X = Timeline.TickToX(tick);
        Ruler.PlayheadTick = tick;
        PianoRoll.PlayheadTick = tick;
        PianoRoll.SoundingNotes = vm.SoundingNotes;
        var recordingHere = vm.RecordingLane >= 0 && vm.RecordingLane < vm.Tracks.Count && vm.Tracks[vm.RecordingLane].Id == vm.Editor.Track?.Id;
        PianoRoll.RecordingPreview = recordingHere ? vm.RecordingPreview : [];

        if (vm.IsPlaying)
        {
            if (vm.Editor.FollowPlayhead && vm.IsEditorVisible)
            {
                PianoRoll.Reveal(tick);
            }

            // Page the arrangement forward when the playhead leaves the view.
            var x = Timeline.TickToX(tick);
            var view = TimelineScroller.Viewport.Width;
            if (view > 0 && (x > TimelineScroller.Offset.X + (view * 0.95) || x < TimelineScroller.Offset.X))
            {
                TimelineScroller.Offset = new Vector(Math.Max(0, x - (view * 0.05)), TimelineScroller.Offset.Y);
            }
        }
    }

    private void SyncTimelineViewport()
    {
        Timeline.VisibleLeft = TimelineScroller.Offset.X;
        Timeline.VisibleWidth = TimelineScroller.Viewport.Width;
        Ruler.ScrollX = TimelineScroller.Offset.X;
        if (Math.Abs(TrackHeaderScroller.Offset.Y - TimelineScroller.Offset.Y) > 0.5)
        {
            TrackHeaderScroller.Offset = new Vector(0, TimelineScroller.Offset.Y);
        }
    }

    private void AddKeyBindings(MainViewModel vm, KeyModifiers command, bool skipMenuGestures)
    {
        void Bind(Key key, KeyModifiers modifiers, System.Windows.Input.ICommand target)
        {
            var isMenuGesture = modifiers.HasFlag(command) && AppMenu.MenuGestures.Contains((key, modifiers & ~command));
            if (!(skipMenuGestures && isMenuGesture))
            {
                KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(key, modifiers), Command = key == Key.OemComma ? target : InWorkspace(target) });
            }
        }

        Bind(Key.OemPeriod, command, vm.PanicCommand);
        Bind(Key.Z, command, vm.UndoCommand);
        Bind(Key.Z, command | KeyModifiers.Shift, vm.RedoCommand);
        Bind(Key.N, command, vm.NewProjectCommand);
        Bind(Key.O, command, vm.OpenCommand);
        Bind(Key.S, command, vm.SaveCommand);
        Bind(Key.S, command | KeyModifiers.Shift, vm.SaveAsCommand);
        Bind(Key.I, command, vm.ImportMidiCommand);
        Bind(Key.E, command, vm.ExportMidiCommand);
        Bind(Key.T, command, vm.AddTrackCommand);
        Bind(Key.G, command, vm.Groups.GroupSelectedCommand);
        Bind(Key.L, command, vm.Loop.LoopSelectionCommand);
        Bind(Key.OemPlus, command, vm.ZoomInCommand);
        Bind(Key.OemMinus, command, vm.ZoomOutCommand);
        Bind(Key.D0, command, vm.ZoomToFitCommand);
        Bind(Key.D0, command | KeyModifiers.Alt, vm.ZoomToLoopCommand);
        Bind(Key.D0, command | KeyModifiers.Shift, vm.ZoomToSelectionCommand);
        Bind(Key.OemComma, command, new CommunityToolkit.Mvvm.Input.RelayCommand(() => ShowSettings()));
    }

    private void SyncSelectedLanes()
    {
        if (_viewModel is { } vm)
        {
            Timeline.SelectedLanes = vm.SelectedTracks.Select(t => vm.Tracks.IndexOf(t)).Where(i => i >= 0).ToHashSet();
        }
    }

    /// <summary>The text field being edited, if any. Single-key shortcuts stand aside while one is focused.</summary>
    internal TextBox? FocusedTextBox() => FocusManager?.GetFocusedElement() as TextBox;

    private bool IsValueControlFocused() =>
        FocusManager?.GetFocusedElement() is Visual focused
        && (focused is Controls.MixerValueControl or Controls.Knob
            || focused.FindAncestorOfType<Controls.MixerValueControl>() is not null
            || focused.FindAncestorOfType<Controls.Knob>() is not null);

    private bool IsInsertNameFocused() =>
        FocusManager?.GetFocusedElement() is Visual focused
        && (focused as Button ?? focused.FindAncestorOfType<Button>()) is { DataContext: MixerInsertViewModel } button
        && button.Classes.Contains("insertName");

    /// <summary>Select All: the text in a focused field, the notes in a focused editor, otherwise every track.</summary>
    internal void SelectAll()
    {
        if (FocusedTextBox() is { } text)
        {
            text.SelectAll();
        }
        else if (IsEditorFocused)
        {
            _viewModel?.Editor.SelectAll();
        }
        else
        {
            _viewModel?.SelectAllTracksCommand.Execute(null);
        }
    }

    /// <summary>Copy, Cut, and Paste act on a focused text field, otherwise on the editor's notes.</summary>
    internal void Copy()
    {
        if (FocusedTextBox() is { } text)
        {
            text.Copy();
        }
        else
        {
            _viewModel?.Editor.Copy();
        }
    }

    internal void Cut()
    {
        if (FocusedTextBox() is { } text)
        {
            text.Cut();
        }
        else if (IsEditorShowing)
        {
            _viewModel?.Editor.Cut();
        }
    }

    internal void Paste()
    {
        if (FocusedTextBox() is { } text)
        {
            text.Paste();
        }
        else if (IsEditorShowing)
        {
            _viewModel?.Editor.Paste();
        }
    }

    /// <summary>Duplicate: the selected notes when an editor has focus, otherwise the selected tracks.</summary>
    internal void Duplicate()
    {
        if (IsEditorFocused && _viewModel?.Editor.HasSelection == true)
        {
            _viewModel.Editor.Duplicate();
        }
        else if (Timeline.IsFocused && _viewModel?.Arrangement.HasClipSelection == true)
        {
            _viewModel.Arrangement.DuplicateSelection();
        }
        else
        {
            _viewModel?.DuplicateTracksCommand.Execute(null);
        }
    }

    /// <summary>Delete: the selected notes when an editor has focus, otherwise the selected tracks.</summary>
    internal void Delete()
    {
        if (IsEditorFocused)
        {
            _viewModel?.Editor.DeleteSelection();
        }
        else if (Timeline.IsFocused && _viewModel?.Arrangement.HasClipSelection == true)
        {
            _viewModel.Arrangement.DeleteSelection();
        }
        else
        {
            _viewModel?.DeleteTracksCommand.Execute(null);
        }
    }

    /// <summary>Starts renaming: the selected clip when the arrangement has focus, otherwise the first selected track.</summary>
    internal void BeginRename()
    {
        if (Timeline.IsFocused && RenameSelectedClip())
        {
            return;
        }

        if (_viewModel?.SelectedTrack is not { } track
            || TrackList.ContainerFromItem(track) is not { } container
            || container.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is not { } name)
        {
            return;
        }

        // Deferred so the key that started the rename cannot also type into the field.
        Dispatcher.UIThread.Post(() =>
        {
            name.Focus();
            name.SelectAll();
        }, DispatcherPriority.Background);
    }

    /// <summary>Renames the one selected clip (Edit ▸ Rename Clip). Returns false when not exactly one clip is selected.</summary>
    internal bool RenameSelectedClip()
    {
        if (_viewModel?.Arrangement.SelectedClips is not { Count: 1 } clips)
        {
            return false;
        }

        BeginClipRename(clips.First());
        return true;
    }

    /// <summary>Opens a text field over a clip's name strip, holding the name it shows.</summary>
    internal void BeginClipRename(ClipId clip)
    {
        if (_viewModel?.Arrangement.DisplayName(clip) is not { } name || Timeline.ClipHeaderBounds(clip) is null)
        {
            return;
        }

        _renamingClip = clip;
        ClipNameBox.Text = name;
        PlaceClipNameBox();

        // Deferred so the key or click that started the rename cannot also reach the field.
        Dispatcher.UIThread.Post(() =>
        {
            ClipNameBox.Focus();
            ClipNameBox.SelectAll();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Keeps the rename field over the visible part of its clip's name strip. When the clip scrolls out of
    /// view the rename is committed; when the clip is gone (undo), committing does nothing.
    /// </summary>
    private void PlaceClipNameBox()
    {
        if (_renamingClip is not { } clip)
        {
            return;
        }

        if (Timeline.ClipHeaderBounds(clip) is not { } bounds)
        {
            EndClipRename(commit: true, refocus: false);
            return;
        }

        Canvas.SetLeft(ClipNameBox, bounds.X);
        Canvas.SetTop(ClipNameBox, bounds.Y - 1);
        ClipNameBox.Width = Math.Clamp(bounds.Width, 120, 320);
        ClipNameBox.Height = bounds.Height + 2;
        ClipNameBox.IsVisible = true;
    }

    private void EndClipRename(bool commit, bool refocus)
    {
        if (_renamingClip is not { } clip)
        {
            return;
        }

        _renamingClip = null;
        ClipNameBox.IsVisible = false;
        if (commit)
        {
            _viewModel?.Arrangement.RenameClip(clip, ClipNameBox.Text ?? string.Empty);
        }

        if (refocus)
        {
            Timeline.Focus();
        }
    }

    internal void ShowPane(LowerPane pane)
    {
        _viewModel?.ShowPaneCommand.Execute(pane);
        if (_viewModel is { IsEditorVisible: true } && pane == LowerPane.PianoRoll)
        {
            Dispatcher.UIThread.Post(() => PianoRoll.Focus(), DispatcherPriority.Background);
        }
    }

    /// <summary>Leaves a text field, so the next keys act on tracks or notes again.</summary>
    private void EndEditing(TextBox editing)
    {
        var row = editing.DataContext is TrackViewModel track ? TrackList.ContainerFromItem(track) : null;
        if (row?.Focus() == true)
        {
            return;
        }

        if (editing.FindAncestorOfType<ListBox>() == EventListBox && EventListBox.Focus())
        {
            return;
        }

        if (PianoRoll.IsEffectivelyVisible && editing.DataContext is EditorViewModel)
        {
            PianoRoll.Focus();
            return;
        }

        Timeline.Focus();
    }

    internal void ShowShortcuts() => _ = Shortcuts.CreateWindow().ShowDialog(this);

    private SplashWindow? _about;

    /// <summary>Shows About Bluestone (the splash, without start-up progress), or brings it forward if it is open.</summary>
    internal void ShowAbout()
    {
        if (_about is { } open)
        {
            open.Activate();
            return;
        }

        _about = SplashWindow.CreateAbout();
        _about.Closed += (_, _) => _about = null;
        _about.Show(this);
    }

    /// <summary>
    /// Single-key and navigation shortcuts. Runs before focused controls (tunnel) so that, for
    /// example, Space plays even when the track list has focus, but never while text is being edited.
    /// Keys that edit notes go to the piano roll while it has focus.
    /// </summary>
    private void OnShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        // While Settings is open, its controls own the single-key shortcuts rather than the workspace underneath.
        if (_viewModel is not { } vm || Settings.IsOpen)
        {
            return;
        }

        if (IsTransportPopoverOpen())
        {
            var popupEditing = FocusedTextBox() is { IsFocused: true } focusedPopupTextBox ? focusedPopupTextBox : null;
            if (popupEditing is null && sender is Popup popup)
            {
                popupEditing = popup.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(textBox => textBox.IsFocused);
            }

            if (popupEditing is not null)
            {
                HandleTextKey(popupEditing, e, vm);
            }

            return;
        }

        var command = CommandModifier;
        var modifiers = e.KeyModifiers;
        if (FocusedTextBox() is { } editing)
        {
            HandleTextKey(editing, e, vm);
            return;
        }

        if (_suppressedCapsKeys.Contains(e.PhysicalKey))
        {
            e.Handled = true;
            return;
        }

        if (CapsLockReaderMayBlock && !_replayingCapsKeys && e.KeyModifiers == KeyModifiers.None && IsCapsModeKey(e.PhysicalKey)
            && !_capsPhysicalKeysDown.Add(e.PhysicalKey) && _capsRead is not null && !_capsReadBypassed
            && KeyboardSemitone(e.PhysicalKey) is not null)
        {
            e.Handled = true;
            return;
        }

        if (vm.Keyboard is { } keyboard && DeferCapsKey(e, down: true))
        {
            e.Handled = true;
            return;
        }

        if (!_replayingCapsKeys && _deferredCapsKeys.Count > 0)
        {
            DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied because the input context changed.");
        }

        if (vm.Keyboard is { } activeKeyboard && HandleKeyboardKeyDown(activeKeyboard, e))
        {
            e.Handled = true;
            return;
        }

        if (PianoRoll.IsFocused && PianoRoll.HandleKey(e.Key, modifiers))
        {
            e.Handled = true;
            return;
        }

        if (IsEditorFocused && modifiers == command && e.Key is Key.C or Key.X or Key.V or Key.D && !UseNativeMenuBar)
        {
            switch (e.Key)
            {
                case Key.C:
                    Copy();
                    break;
                case Key.X:
                    Cut();
                    break;
                case Key.V:
                    Paste();
                    break;
                default:
                    Duplicate();
                    break;
            }

            e.Handled = true;
            return;
        }

        // A focused fader, pan, or knob owns its value keys; the transport, selection, and Delete must not take them.
        if (e.Key is Key.Home or Key.End or Key.Up or Key.Down or Key.Left or Key.Right or Key.PageUp or Key.PageDown or Key.Delete or Key.Back
            && modifiers is KeyModifiers.None or KeyModifiers.Shift
            && IsValueControlFocused())
        {
            return;
        }

        // A focused chain junction or Out strip clip lamp owns Delete: it clears that latched clip, never deletes the device
        // beside it or the selected track.
        if (e.Key is Key.Delete or Key.Back && modifiers == KeyModifiers.None
            && FocusManager?.GetFocusedElement() is { } clipFocus
            && (clipFocus is Controls.ChainJunction || clipFocus is Button clipLamp && clipLamp.Classes.Contains("outClip")))
        {
            return;
        }

        // A focused mixer insert name takes Space to turn its device on or off (MixerConsoleView.ToggleInsertPower).
        if (e.Key == Key.Space && modifiers == KeyModifiers.None && IsInsertNameFocused())
        {
            return;
        }

        if (e.Key is Key.Return or Key.Enter or Key.Space && modifiers == KeyModifiers.None
            && FocusManager?.GetFocusedElement() is { } snapFocus
            && ReferenceEquals(snapFocus, PlayheadSnapButton))
        {
            return;
        }

        // Enter activates toolbar and transport controls rather than renaming a track. Space remains the play shortcut.
        if (e.Key is Key.Return or Key.Enter && modifiers == KeyModifiers.None
            && FocusManager?.GetFocusedElement() is { } focused
            && (ReferenceEquals(focused, InspectorButton) || ReferenceEquals(focused, BrowserButton)
                || ReferenceEquals(focused, MixerButton) || ReferenceEquals(focused, EditorsButton) || ReferenceEquals(focused, SettingsButton)
                || focused is Button transportButton && transportButton.GetVisualAncestors().Contains(TransportBar)))
        {
            return;
        }

        System.Windows.Input.ICommand? target = (e.Key, modifiers) switch
        {
            (Key.Space, KeyModifiers.None) => vm.PlayPauseCommand,
            (Key.R, KeyModifiers.None) or (Key.Multiply, KeyModifiers.None) => vm.RecordCommand,
            (Key.K, KeyModifiers.None) => vm.ToggleMetronomeCommand,
            (Key.Home, KeyModifiers.None) => vm.ReturnToStartCommand,
            (Key.End, KeyModifiers.None) => vm.GoToEndCommand,
            (Key.OemComma, KeyModifiers.None) => vm.PreviousBarCommand,
            (Key.OemPeriod, KeyModifiers.None) => vm.NextBarCommand,
            (Key.L, KeyModifiers.None) => vm.Loop.ToggleCommand,
            (Key.M, KeyModifiers.None) => vm.ToggleMuteCommand,
            (Key.S, KeyModifiers.None) => vm.ToggleSoloCommand,
            (Key.I, KeyModifiers.None) => vm.ToggleInspectorCommand,
            (Key.B, KeyModifiers.Shift) => vm.Workspace.Browser.ToggleCommand,
            _ => null,
        };

        if (target is not null)
        {
            target.Execute(null);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.P when modifiers == KeyModifiers.None:
                ShowPane(LowerPane.PianoRoll);
                e.Handled = true;
                break;
            case Key.B when modifiers == KeyModifiers.None:
                vm.Arrangement.SplitAtPlayhead();
                e.Handled = true;
                break;
            case Key.E when modifiers == KeyModifiers.None:
                ShowPane(LowerPane.Devices);
                e.Handled = true;
                break;
            case Key.D when modifiers == KeyModifiers.None:
                ShowPane(LowerPane.EventList);
                e.Handled = true;
                break;
            case Key.D1 or Key.D2 or Key.D3 when modifiers == KeyModifiers.None:
                vm.Editor.Tool = e.Key switch { Key.D1 => EditTool.Arrow, Key.D2 => EditTool.Pencil, _ => EditTool.Eraser };
                e.Handled = true;
                break;
            case Key.Delete or Key.Back when modifiers == KeyModifiers.None:
                Delete();
                e.Handled = true;
                break;
            case Key.Return or Key.Enter when modifiers == KeyModifiers.None && !IsEditorFocused && !IsBrowserFocused:
                BeginRename();
                e.Handled = true;
                break;
            case Key.Up or Key.Down when (modifiers is KeyModifiers.None or KeyModifiers.Shift) && !TrackList.IsKeyboardFocusWithin && !EventListBox.IsKeyboardFocusWithin:
                vm.SelectAdjacent(e.Key == Key.Up ? -1 : 1, extend: modifiers == KeyModifiers.Shift);
                e.Handled = true;
                break;
            case Key.A when modifiers == command:
                SelectAll();
                e.Handled = true;
                break;
            case Key.D when modifiers == command && !UseNativeMenuBar:
                Duplicate();
                e.Handled = true;
                break;
            case Key.OemQuestion when modifiers.HasFlag(command):
                ShowShortcuts();
                e.Handled = true;
                break;
        }
    }

    private bool IsBrowserFocused => BrowserDock.IsKeyboardFocusWithin;

    private bool IsTransportPopoverOpen() =>
        TempoMeterButton.Flyout?.IsOpen == true
        || (FlyoutBase.GetAttachedFlyout(LoopChip) as Flyout)?.IsOpen == true
        || (FlyoutBase.GetAttachedFlyout(CountInButton) as Flyout)?.IsOpen == true
        || (FlyoutBase.GetAttachedFlyout(ComputerKeyboardButton) as Flyout)?.IsOpen == true;

    /// <summary>
    /// Computer keyboard notes, by physical position so the layout is the same on AZERTY and others:
    /// the home row plays white keys from C, the row above plays black keys.
    /// </summary>
    private static int? KeyboardSemitone(PhysicalKey key) => key switch
    {
        PhysicalKey.A => 0,
        PhysicalKey.W => 1,
        PhysicalKey.S => 2,
        PhysicalKey.E => 3,
        PhysicalKey.D => 4,
        PhysicalKey.F => 5,
        PhysicalKey.T => 6,
        PhysicalKey.G => 7,
        PhysicalKey.Y => 8,
        PhysicalKey.H => 9,
        PhysicalKey.U => 10,
        PhysicalKey.J => 11,
        PhysicalKey.K => 12,
        PhysicalKey.O => 13,
        PhysicalKey.L => 14,
        PhysicalKey.P => 15,
        PhysicalKey.Semicolon => 16,
        PhysicalKey.Quote => 17,
        _ => null,
    };

    /// <summary>
    /// While the computer keyboard is on, note keys and Z/X (octave) and C/V (velocity)
    /// belong to it; everything else, including Space and command shortcuts, still works.
    /// </summary>
    private static bool HandleKeyboardKeyDown(ComputerKeyboardViewModel keyboard, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None)
        {
            return false;
        }

        if (!keyboard.IsEnabled)
        {
            return false;
        }

        if (KeyboardSemitone(e.PhysicalKey) is { } semitone)
        {
            keyboard.Press(semitone);
            return true;
        }

        switch (e.PhysicalKey)
        {
            case PhysicalKey.Z:
                keyboard.OctaveDownCommand.Execute(null);
                return true;
            case PhysicalKey.X:
                keyboard.OctaveUpCommand.Execute(null);
                return true;
            case PhysicalKey.C:
                keyboard.VelocityDownCommand.Execute(null);
                return true;
            case PhysicalKey.V:
                keyboard.VelocityUpCommand.Execute(null);
                return true;
            default:
                return false;
        }
    }

    private void OnKeyboardKeyUp(object? sender, KeyEventArgs e)
    {
        if (!_replayingCapsKeys)
        {
            _capsPhysicalKeysDown.Remove(e.PhysicalKey);
        }

        if (_suppressedCapsKeys.Remove(e.PhysicalKey))
        {
            if (_viewModel?.Keyboard is { } suppressedKeyboard && KeyboardSemitone(e.PhysicalKey) is { } suppressedNote)
            {
                suppressedKeyboard.Release(suppressedNote);
            }
            e.Handled = true;
            return;
        }

        if (_viewModel?.Keyboard is not { } keyboard)
        {
            return;
        }

        var semitone = KeyboardSemitone(e.PhysicalKey);
        if (_deferredCapsKeys.Any(key => key.Down && key.PhysicalKey == e.PhysicalKey) && DeferCapsKey(e, down: false))
        {
            if (semitone is { } held)
            {
                keyboard.Release(held);
            }
            e.Handled = true;
        }
        else if (keyboard.IsEnabled && semitone is { } held)
        {
            keyboard.Release(held);
            e.Handled = true;
        }
    }

    private void OnGlowChanged(object? sender, EventArgs e) => UpdateEditorHeaderStyle();

    private void UpdateEditorHeaderStyle()
    {
        if (_viewModel?.EditorWindows is { } editors)
        {
            editors.HeaderStyle = new PluginEditorHeaderStyle(
                Palette.PanelHeader.ToUInt32() & 0xFFFFFF,
                Palette.TextMuted.ToUInt32() & 0xFFFFFF,
                Palette.Accent.ToUInt32() & 0xFFFFFF,
                Palette.Token("Text.DisabledColor").ToUInt32() & 0xFFFFFF,
                (ushort)(Glow.IsOn ? Math.Round(Glow.Strength * 100) : 0));
        }
    }

    private uint CurrentInputTime() => InputTimestampReader?.Invoke() ?? _rawInputTime ?? SystemCapsLock.InputTime();

    private uint CurrentClockTime() => InputTimestampReader?.Invoke() ?? SystemCapsLock.InputTime();

    private void OnRawInput(RawInputEventArgs input)
    {
        _rawInputTime = unchecked((uint)RawInputAccess.Timestamp(input));
        if (_deferredCapsKeys.Count > 0 && input is RawPointerEventArgs pointer
            && RawInputAccess.PointerType(pointer) is RawPointerEventType.LeftButtonDown or RawPointerEventType.RightButtonDown
                or RawPointerEventType.MiddleButtonDown or RawPointerEventType.XButton1Down or RawPointerEventType.XButton2Down
                or RawPointerEventType.NonClientLeftButtonDown or RawPointerEventType.TouchBegin or RawPointerEventType.Wheel)
        {
            DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied because the input context changed.");
        }

        if (input is RawKeyEventArgs key
            && (RawInputAccess.PhysicalKey(key) == PhysicalKey.CapsLock || RawInputAccess.Key(key) == Key.CapsLock))
        {
            var down = RawInputAccess.KeyType(key) == RawKeyEventType.KeyDown;
            ObserveCapsLock(down ? CapsLockObservationKind.Event : CapsLockObservationKind.Snapshot, keyRelease: !down);
        }
    }

    private void OnKeyboardTimelineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ComputerKeyboardViewModel.IsEnabled) && _capsRead is not null && !_applyingCapsRead)
        {
            DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied because MIDI was toggled.");
            if (_capsReadTimedOut || _capsKeyBufferBlocked)
            {
                _capsReadBypassed = true;
                _discardCapsRead = true;
                _pendingCapsEvent = null;
                _pendingCapsSnapshot = null;
            }
        }

        if (e.PropertyName != nameof(ComputerKeyboardViewModel.TimelineStatus)
            || sender is not ComputerKeyboardViewModel keyboard
            || keyboard.TimelineStatus == KeyboardTimelineResult.Applied)
        {
            return;
        }

        var failure = keyboard.TimelineStatus;
        _viewModel?.ReportKeyboardOrderingWarning(
            $"An input could not be ordered ({failure}) and may not have been applied. Input history was reset; retry the action if needed. Late inputs may also be discarded.");
        DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied because input ordering was reset.");
        bool? capsLock;
        if (CapsLockReaderMayBlock)
        {
            _discardCapsRead = true;
            _pendingCapsEvent = null;
            _pendingCapsSnapshot = null;
            capsLock = keyboard.ObservedCapsLock;
        }
        else
        {
            capsLock = CapsLockReader() ?? keyboard.ObservedCapsLock;
        }

        keyboard.ResetTimestampedHistory(CurrentClockTime(), capsLock, keyboard.IsEnabled);
    }

    /// <summary>Notices a Caps Lock change that raised no key event (macOS) and observes it as a key press would.</summary>
    internal void PollCapsLockState()
    {
        if (!PollCapsLock || CapsLockReaderMayBlock || !(IsActiveReader?.Invoke() ?? IsActive) || _capsReadClosed
            || _viewModel?.Keyboard is not { ObservedCapsLock: { } observed } keyboard
            || CapsLockReader() is not { } state || state == observed)
        {
            return;
        }

        // Never invent a timestamp: if the clock hasn't advanced past the last Caps Lock observation, retry next frame.
        var now = CurrentClockTime();
        if (_lastCapsTimestamp is { } last && unchecked((int)(now - last)) <= 0)
        {
            return;
        }

        _lastCapsTimestamp = now;
        _ = keyboard.ObserveCapsLock(state, now, CapsLockObservationKind.Event);
    }

    private void ObserveCapsLock(CapsLockObservationKind kind = CapsLockObservationKind.Snapshot, bool keyRelease = false)
    {
        if (_viewModel?.Keyboard is not { } keyboard || _capsReadClosed)
        {
            return;
        }

        var request = new CapsLockReadRequest(
            kind == CapsLockObservationKind.Event ? CurrentInputTime() : CurrentClockTime(), kind);
        if (!CapsLockReaderMayBlock)
        {
            if (CapsLockReader() is { } state)
            {
                // Only a same-timestamp duplicate of the last observation is dropped; later snapshots stay in the history for late replay.
                if (PollCapsLock && request.Kind == CapsLockObservationKind.Snapshot && state == keyboard.ObservedCapsLock
                    && request.Timestamp == _lastCapsTimestamp)
                {
                    return;
                }

                _lastCapsTimestamp = request.Timestamp;
                _ = keyboard.ObserveCapsLock(state, request.Timestamp, request.Kind);
            }
            return;
        }

        if (_capsRead is not null && _capsReadBypassed && kind == CapsLockObservationKind.Snapshot)
        {
            return;
        }

        if (_capsRead is null)
        {
            StartCapsLockRead(request);
        }
        else if (keyRelease)
        {
            _pendingCapsSnapshot = request;
        }
        else if (kind == CapsLockObservationKind.Snapshot
            && (_capsReadKind == CapsLockObservationKind.Event || _pendingCapsEvent is not null))
        {
            DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied because focus changed.");
            _pendingCapsSnapshot = request;
        }
        else
        {
            if (kind == CapsLockObservationKind.Event)
            {
                DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied because Caps Lock changed again.");
            }

            if ((_capsReadKind == CapsLockObservationKind.Event || _pendingCapsEvent is not null) && !_reportedCapsOverlap)
            {
                _reportedCapsOverlap = true;
                _viewModel?.ReportKeyboardOrderingWarning(
                    "Caps Lock changed while its previous state was still being read. Use a keyboard button if the resulting MIDI state is not what you intended.");
            }

            _discardCapsRead = true;
            _pendingCapsEvent = kind == CapsLockObservationKind.Event ? request : null;
            _pendingCapsSnapshot = kind == CapsLockObservationKind.Snapshot ? request : null;
        }

        if (kind == CapsLockObservationKind.Event)
        {
            _capsReadBypassed = false;
        }
    }

    private void StartCapsLockRead(CapsLockReadRequest request)
    {
        _capsReadKind = request.Kind;
        _discardCapsRead = false;
        _capsReadTimedOut = false;
        _capsReadBypassed = false;
        var read = Task.Run(CapsLockReader);
        _capsRead = read;
        _ = AwaitCapsLockReadAsync(read, request);
    }

    private async Task AwaitCapsLockReadAsync(Task<bool?> read, CapsLockReadRequest request)
    {
        using var timeout = new CancellationTokenSource();
        if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(1), timeout.Token)).ConfigureAwait(false) != read)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_capsReadClosed && ReferenceEquals(_capsRead, read) && !read.IsCompleted)
                {
                    _capsReadTimedOut = true;
                    DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied. Use a keyboard button and retry.");
                    ReportCapsLockReadFailure("Reading Caps Lock is delayed. Use a keyboard button to change MIDI.");
                }
            });
            await Task.WhenAny(read).ConfigureAwait(false);
        }
        else
        {
            timeout.Cancel();
        }

        Dispatcher.UIThread.Post(() => FinishCapsLockRead(read, request));
    }

    private void FinishCapsLockRead(Task<bool?> read, CapsLockReadRequest request)
    {
        if (read.IsFaulted)
        {
            System.Diagnostics.Trace.TraceError($"Reading Caps Lock failed: {read.Exception}");
        }

        if (_capsReadClosed || !ReferenceEquals(_capsRead, read))
        {
            return;
        }

        _capsRead = null;
        if (read.IsFaulted)
        {
            ReportCapsLockReadFailure("Caps Lock could not be read. Use a keyboard button to change MIDI.");
            DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied. Use a keyboard button and retry.");
            _pendingCapsEvent = null;
            _pendingCapsSnapshot = null;
        }
        else if (read.IsCanceled || read.Result is not { } state)
        {
            ReportCapsLockReadFailure("Caps Lock could not be read. Use a keyboard button to change MIDI.");
            DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied. Use a keyboard button and retry.");
            _pendingCapsEvent = null;
            _pendingCapsSnapshot = null;
        }
        else
        {
            _reportedCapsReadFailure = false;
            if (!_discardCapsRead && _viewModel?.Keyboard is { } keyboard)
            {
                _applyingCapsRead = true;
                try
                {
                    _ = keyboard.ObserveCapsLock(state, request.Timestamp, request.Kind);
                }
                finally
                {
                    _applyingCapsRead = false;
                }
            }
        }

        if (_pendingCapsEvent is { } pendingEvent)
        {
            _pendingCapsEvent = null;
            StartCapsLockRead(pendingEvent);
        }
        else if (_pendingCapsSnapshot is { } pendingSnapshot)
        {
            _pendingCapsSnapshot = null;
            StartCapsLockRead(pendingSnapshot);
        }
        else
        {
            _reportedCapsOverlap = false;
            _capsKeyBufferBlocked = false;
            ReplayDeferredCapsKeys();
        }
    }

    private void ReportCapsLockReadFailure(string message)
    {
        if (!_reportedCapsReadFailure)
        {
            _reportedCapsReadFailure = true;
            System.Diagnostics.Trace.TraceWarning(message);
            _viewModel?.ReportKeyboardOrderingWarning(message);
        }
    }

    private bool DeferCapsKey(KeyEventArgs e, bool down)
    {
        if (!CapsLockReaderMayBlock || _capsRead is null || _capsReadBypassed || _replayingCapsKeys
            || Settings.IsOpen || IsTransportPopoverOpen() || FocusedTextBox() is not null
            || (down && e.KeyModifiers != KeyModifiers.None) || !IsCapsModeKey(e.PhysicalKey))
        {
            return false;
        }

        if (_capsReadTimedOut || _capsKeyBufferBlocked)
        {
            if (down)
            {
                _suppressedCapsKeys.Add(e.PhysicalKey);
            }
            return true;
        }

        if (_deferredCapsKeys.Count == DeferredCapsKeyLimit)
        {
            DiscardDeferredCapsKeys("Too many keyboard inputs were waiting for Caps Lock. Use a keyboard button and retry.");
            _capsKeyBufferBlocked = true;
            if (down)
            {
                _suppressedCapsKeys.Add(e.PhysicalKey);
            }
            return true;
        }

        if (_deferredCapsKeys.Count == 0)
        {
            _deferredCapsFocus = FocusManager?.GetFocusedElement();
            _deferredCapsProject = _viewModel?.Project;
            _deferredCapsTarget = _viewModel?.RecordTarget?.Id;
        }

        _deferredCapsKeys.Add(new DeferredCapsKey(e.Key, e.PhysicalKey, e.KeyModifiers, down));
        return true;
    }

    private static bool IsCapsModeKey(PhysicalKey key) =>
        KeyboardSemitone(key) is not null || key is PhysicalKey.Z or PhysicalKey.X or PhysicalKey.C or PhysicalKey.V;

    private void DiscardDeferredCapsKeys(string message)
    {
        if (_deferredCapsKeys.Count == 0)
        {
            return;
        }

        foreach (var key in _deferredCapsKeys)
        {
            if (key.Down)
            {
                _suppressedCapsKeys.Add(key.PhysicalKey);
            }
            else
            {
                _suppressedCapsKeys.Remove(key.PhysicalKey);
            }
        }

        _deferredCapsKeys.Clear();
        _deferredCapsFocus = null;
        _deferredCapsProject = null;
        _deferredCapsTarget = null;
        _viewModel?.Keyboard?.ReleaseAll();
        _viewModel?.ReportKeyboardOrderingWarning(message);
    }

    private void ReplayDeferredCapsKeys()
    {
        if (_deferredCapsKeys.Count == 0)
        {
            return;
        }

        if (!ReferenceEquals(_deferredCapsFocus, FocusManager?.GetFocusedElement())
            || !ReferenceEquals(_deferredCapsProject, _viewModel?.Project)
            || _deferredCapsTarget != _viewModel?.RecordTarget?.Id
            || Settings.IsOpen || IsTransportPopoverOpen() || FocusedTextBox() is not null)
        {
            DiscardDeferredCapsKeys("Keyboard input waiting for Caps Lock was not applied because the input context changed.");
            return;
        }

        var droppedNote = false;
        if (_viewModel?.Keyboard is { IsEnabled: true })
        {
            for (var i = _deferredCapsKeys.Count - 1; i >= 0; i--)
            {
                var key = _deferredCapsKeys[i];
                if (KeyboardSemitone(key.PhysicalKey) is null)
                {
                    continue;
                }

                if (key.Down && _capsPhysicalKeysDown.Contains(key.PhysicalKey))
                {
                    _suppressedCapsKeys.Add(key.PhysicalKey);
                }
                _deferredCapsKeys.RemoveAt(i);
                droppedNote = true;
            }
        }

        if (droppedNote)
        {
            _viewModel?.ReportKeyboardOrderingWarning("Notes pressed while Caps Lock was being read were not applied. Retry them.");
        }

        var keys = _deferredCapsKeys.ToArray();
        _deferredCapsKeys.Clear();
        _deferredCapsFocus = null;
        _deferredCapsProject = null;
        _deferredCapsTarget = null;
        _replayingCapsKeys = true;
        try
        {
            foreach (var key in keys)
            {
                var input = new KeyEventArgs { Key = key.Key, PhysicalKey = key.PhysicalKey, KeyModifiers = key.Modifiers, Source = this };
                if (key.Down)
                {
                    OnShortcutKeyDown(this, input);
                }
                else
                {
                    OnKeyboardKeyUp(this, input);
                }
            }
        }
        finally
        {
            _replayingCapsKeys = false;
        }
    }

    private readonly record struct CapsLockReadRequest(uint Timestamp, CapsLockObservationKind Kind);

    private readonly record struct DeferredCapsKey(Key Key, PhysicalKey PhysicalKey, KeyModifiers Modifiers, bool Down);

    private sealed class RawInputObserver(Action<RawInputEventArgs> onNext) : IObserver<RawInputEventArgs>
    {
        public void OnNext(RawInputEventArgs value) => onNext(value);

        public void OnError(Exception error) => System.Diagnostics.Trace.TraceError($"Raw input observation failed: {error}");

        public void OnCompleted() { }
    }

    // Avalonia's reference assembly hides these raw-input members, though they exist in its runtime API.
    private static class RawInputAccess
    {
        public static readonly Func<RawInputEventArgs, ulong> Timestamp = Getter<RawInputEventArgs, ulong>("Timestamp");
        public static readonly Func<RawKeyEventArgs, PhysicalKey> PhysicalKey = Getter<RawKeyEventArgs, PhysicalKey>("PhysicalKey");
        public static readonly Func<RawKeyEventArgs, Key> Key = Getter<RawKeyEventArgs, Key>("Key");
        public static readonly Func<RawKeyEventArgs, RawKeyEventType> KeyType = Getter<RawKeyEventArgs, RawKeyEventType>("Type");
        public static readonly Func<RawPointerEventArgs, RawPointerEventType> PointerType = Getter<RawPointerEventArgs, RawPointerEventType>("Type");
        public static readonly Func<IInputManager, IObservable<RawInputEventArgs>> PreProcess = Getter<IInputManager, IObservable<RawInputEventArgs>>("PreProcess");
        public static readonly Func<IInputManager, IObservable<RawInputEventArgs>> PostProcess = Getter<IInputManager, IObservable<RawInputEventArgs>>("PostProcess");

        public static IInputManager Manager()
        {
            var locator = typeof(AvaloniaLocator).GetProperty("Current")?.GetValue(null)
                ?? throw new InvalidOperationException("Avalonia's input service locator is unavailable.");
            var getService = locator.GetType().GetMethod("GetService", [typeof(Type)])
                ?? throw new InvalidOperationException("Avalonia's input service resolver is unavailable.");
            return getService.Invoke(locator, [typeof(IInputManager)]) as IInputManager
                ?? throw new InvalidOperationException("Avalonia input observation is unavailable.");
        }

        private static Func<T, TResult> Getter<T, TResult>(string name) =>
            typeof(T).GetProperty(name)?.GetMethod?.CreateDelegate<Func<T, TResult>>()
            ?? throw new InvalidOperationException($"Avalonia's raw input {name} is unavailable.");
    }

    /// <summary>
    /// Return commits a field and Escape cancels it; everything else belongs to the field. Track
    /// names, LCD fields, event cells, and the note inspector commit when focus leaves them.
    /// </summary>
    private void HandleTextKey(TextBox editing, KeyEventArgs e, MainViewModel vm)
    {
        if (e.Key is not (Key.Return or Key.Enter or Key.Escape))
        {
            return;
        }

        if (editing == ClipNameBox)
        {
            EndClipRename(commit: e.Key != Key.Escape, refocus: true);
            e.Handled = true;
            return;
        }

        if (editing.Classes.Contains("inline") && editing.DataContext is TrackViewModel track)
        {
            if (e.Key == Key.Escape)
            {
                editing.Text = track.Name;
            }
            else if (!string.IsNullOrWhiteSpace(editing.Text))
            {
                track.Name = editing.Text.Trim();
            }
        }
        else if (editing == TempoBox || editing == MeterBox || editing == LoopStartBox || editing == LoopLengthBox)
        {
            if (e.Key == Key.Escape)
            {
                editing.Text = editing == TempoBox ? vm.TempoText
                    : editing == MeterBox ? vm.MeterText
                    : editing == LoopStartBox ? vm.Loop.StartText
                    : vm.Loop.LengthText;
            }

            if (editing == TempoBox || editing == MeterBox)
            {
                TempoMeterButton.Focus(NavigationMethod.Tab);
                TempoMeterButton.Flyout?.Hide();
            }
            else
            {
                LoopButton.Focus(NavigationMethod.Tab);
                AttachedPopover(LoopChip).Hide();
            }

            e.Handled = true;
            return;
        }
        else if (editing.Classes.Contains("commit") && e.Key == Key.Escape)
        {
            // Restore the bound value so leaving the field commits nothing.
            BindingOperations.GetBindingExpressionBase(editing, TextBox.TextProperty)?.UpdateTarget();
        }
        else if (!editing.Classes.Contains("commit"))
        {
            return;
        }

        EndEditing(editing);
        e.Handled = true;
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeConfirmed || _viewModel is null)
        {
            return;
        }

        e.Cancel = true;
        if (await _viewModel.ConfirmCloseAsync())
        {
            _closeConfirmed = true;
            _viewModel.SaveLayout();
            foreach (var window in _detached.Values.ToList())
            {
                window.CloseFromLayout();
            }

            _detached.Clear();
            _frameTimer.Stop();
            _autosaveTimer.Stop();
            _panicFlashTimer.Stop();
            Close();
        }
    }
}
