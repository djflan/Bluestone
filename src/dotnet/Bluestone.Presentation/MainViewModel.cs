using System.Collections.ObjectModel;
using System.Globalization;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Application.Status;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Infrastructure.Projects;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Files;
using Bluestone.Playback;
using Bluestone.Plugins;
using Bluestone.Presentation.Timeline;
using Bluestone.Profiles;
using Bluestone.Signal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Bluestone.Presentation;

public enum MessageSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>The tabs of the detail region below the arranger: the Device View shown there, then the editors.</summary>
public enum LowerPane
{
    Devices,
    Mixer,
    PianoRoll,
    EventList,
    Monitor,
    Messages,
}

/// <summary>An input choice; <see cref="Id"/> is null for "all inputs".</summary>
public sealed record InputOption(EndpointId? Id, string Name)
{
    public static readonly InputOption All = new(null, "All MIDI Inputs");

    public override string ToString() => Name;
}

/// <summary>A line in the messages panel. Severity is always also spelled out in text.</summary>
public sealed record MessageItem(MessageSeverity Severity, string Source, string Text)
{
    public string SeverityText => Severity.ToString();
}

/// <summary>A beat displayed by the transport.</summary>
public sealed class TransportBeatSegment : ObservableObject
{
    private bool _isCurrent;
    private bool _isPast;
    private long _pulse;

    internal TransportBeatSegment(int beatNumber, bool isCurrent, bool isPast, long pulse)
    {
        BeatNumber = beatNumber;
        _isCurrent = isCurrent;
        _isPast = isPast;
        _pulse = pulse;
    }

    public int BeatNumber { get; }

    public bool IsCurrent
    {
        get => _isCurrent;
        private set => SetProperty(ref _isCurrent, value);
    }

    public bool IsPast
    {
        get => _isPast;
        private set => SetProperty(ref _isPast, value);
    }

    public long Pulse
    {
        get => _pulse;
        private set => SetProperty(ref _pulse, value);
    }

    internal void SetPosition(bool isCurrent, bool isPast, long pulse)
    {
        IsCurrent = isCurrent;
        IsPast = isPast;
        if (isCurrent)
        {
            Pulse = pulse;
        }
    }
}

/// <summary>
/// The main window's state and commands. A thin client of <see cref="ProjectSession"/> and
/// <see cref="PlaybackController"/>: it owns no musical data and never schedules MIDI.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxMessages = 500;
    private const int MaxMonitorEntries = 400;

    private readonly ProjectSession _session;
    private readonly PlaybackController _playback;
    private readonly EndpointDirectory _endpoints;
    private readonly IUserInteraction _ui;
    private readonly PluginDeviceHost? _plugins;
    private readonly IUiDispatcher _dispatcher;
    private readonly MidiMonitor? _monitor;
    private readonly ObservableCollection<TransportBeatSegment> _transportBeatSegments = CreateTransportBeatSegments(4, 1, 0);
    private IReadOnlyList<EndpointDescriptor> _outputDescriptors = [];
    private int _refreshing;
    private int _refreshAgain;
    private long _lastInputCount;
    private int _inputActivityFrames;
    private long _lastTransportBeatBar = -1;
    private int _lastTransportBeat = -1;
    private long _lastTransportTick = long.MinValue;
    private long _lastTransportLoopWraps;
    private long _transportBeatPulse;
    private bool _wasCountingIn;
    private TimeSpan _countInDisplayStartedAt;
    private TimeSpan _countInDisplayBeatLength;
    private int _countInDisplayBeatCount = 4;
    private long _countInDisplayTicksPerBeat;
    private int _countInDisplayBars = 1;
    private long _lastCountInBeatIndex = -1;
    private long _countInDisplayGeneration;
    private long _lastCountInDisplayGeneration = -1;
    private ProjectId _workspaceProject;
    private string? _workspacePath;
    private int _statusQueued;

    public MainViewModel(ProjectSession session, PlaybackController playback, EndpointDirectory endpoints, IUserInteraction ui, IUiDispatcher dispatcher, MidiMonitor? monitor = null, ComputerKeyboardViewModel? keyboard = null, PluginDeviceHost? plugins = null, ActivityLog? activities = null)
    {
        Activities = activities ?? new ActivityLog();
        Keyboard = keyboard;
        _plugins = plugins;
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _playback = playback ?? throw new ArgumentNullException(nameof(playback));
        _endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _monitor = monitor;
        TransportBeatSegments = new ReadOnlyObservableCollection<TransportBeatSegment>(_transportBeatSegments);
        Display.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DisplayViewModel.BeatLamps))
            {
                UpdateTransportBeatFade();
                OnPropertyChanged(nameof(TransportBeatsFlash));
            }
        };
        Project = session.Project;
        Selection = new SelectionViewModel(this);
        Browser = new BrowserViewModel(this);
        MixerConsole = new MixerConsoleViewModel(this);
        Workspace = new WorkspaceViewModel(this, Browser);
        _workspaceProject = session.Project.Id;
        _workspacePath = session.FilePath;
        Connections = new ConnectionsViewModel(this);
        Racks = new RacksViewModel(this);
        Editor = new EditorViewModel(this);
        Arrangement = new ArrangementViewModel(this);
        Loop = new ArrangerLoopViewModel(this);
        Arrangement.Changed += (_, _) =>
        {
            Loop.SelectionChanged();
            ZoomToSelectionCommand.NotifyCanExecuteChanged();
        };
        Editor.Changed += (_, _) =>
        {
            Loop.SelectionChanged();
            ZoomToSelectionCommand.NotifyCanExecuteChanged();
        };
        Display.SaveFailed += (_, reason) => AddMessage(MessageSeverity.Warning, "Settings", $"Display settings could not be saved, so they apply only until Bluestone closes: {reason}");
        Display.ThemeSaveFailed += (_, reason) => AddMessage(MessageSeverity.Warning, "Settings", $"The theme could not be saved, so its color changes apply only until Bluestone closes: {reason}");
        AudioClip = new AudioClipViewModel(this);
        Arrangement.Changed += (_, _) => AudioClip.Sync(Project.Sequence, Arrangement.SelectedClips);
        ClipLoop = new ClipLoopViewModel(this);
        Arrangement.Changed += (_, _) => ClipLoop.Sync();
        Groups = new GroupsViewModel(this);
        EventList = new EventListViewModel(this, Editor);
        SelectedTracks.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(SelectedTrack));
            SyncSelection();
            MixerConsole.SyncSelection();
            EditorWindows?.SelectionChanged();
            SyncEditor();
            Arrangement.KeepOnTracks([.. SelectedTracks.Select(t => t.Id)]);
            Groups.SyncSelection();
            ApplyThru();
        };
        ApplyMetronome();
        if (keyboard is not null)
        {
            keyboard.ChannelSource = () => (_playback.Recorder.RecordingTrack ?? RecordTarget?.Id) is { } track ? _playback.ChannelFor(track).Index : 0;
            keyboard.RefreshChannel();
        }

        // Session work may finish on a thread-pool thread; view state is only touched on the UI thread.
        _session.Changed += (_, _) => _dispatcher.Run(() =>
        {
            OnSessionChanged();
            Keyboard?.RefreshChannel();
        });
        _endpoints.EndpointsChanged += (_, _) => _dispatcher.Post(() => _ = RefreshAsync());
        _playback.RecordingInterrupted += (_, _) => _dispatcher.Post(() =>
        {
            if (_playback.Recorder.IsRecording)
            {
                AddMessage(MessageSeverity.Warning, "Record", "The audio engine stopped while recording, so recording ended there.");
                ReportTake(_playback.FinishRecording());
            }
        });
        if (_plugins is not null)
        {
            EditorWindows = new PluginEditorWindows(this, _plugins, _dispatcher);
            _playback.UseDevices(_plugins.Extend(DeviceCatalog.BuiltIn));
            _playback.Live.UsePlugins(_plugins.InstanceOf);
            // A plugin MIDI effect that stops or comes back changes what goes into the plan, so recompile it too.
            _plugins.StatusChanged += (_, device) => _dispatcher.Post(() =>
            {
                // Track rows say when their instrument is unavailable, so they are synced too, not only the selection.
                SyncTracks();
                if (_plugins.ShapesThePlan(device))
                {
                    _ = RefreshAsync();
                }
            });

            // A parameter the plugin changed itself (in its editor) is stored in the project, which stays the authority.
            // A plugin preset moves thousands of parameters at once: what arrives together is recorded as one edit.
            var pluginEdits = new UiBatcher<PluginParameterEdit>(_dispatcher, _plugins.RecordEdits);
            _plugins.ParameterEdited += (_, edit) => pluginEdits.Add(edit);

            // A worker process that ends takes every device in it down; say which ones went together.
            _plugins.Crashed += (_, crash) => _dispatcher.Post(() =>
            {
                AddMessage(MessageSeverity.Warning, "Plugins", CrashMessage(crash));
                SyncSelection();
            });

            // A rescan that finds or loses plugins changes the catalog; devices whose plugin was found start.
            _plugins.AvailableChanged += (_, _) => _dispatcher.Post(() => _ = OnPluginsChangedAsync());
        }

        // The status line: the newest running activity, otherwise the latest message. Activities report from any
        // thread; updates are coalesced into one pending UI-thread pass.
        Messages.CollectionChanged += (_, _) => UpdateStatus();
        Activities.Changed += (_, _) =>
        {
            if (Interlocked.Exchange(ref _statusQueued, 1) == 0)
            {
                _dispatcher.Post(() =>
                {
                    Volatile.Write(ref _statusQueued, 0);
                    UpdateStatus();
                });
            }
        };
        Activities.Ended += (_, ended) => _dispatcher.Run(() => AddMessage(
            ended.Outcome switch
            {
                ActivityOutcome.Failed => MessageSeverity.Error,
                ActivityOutcome.Warning => MessageSeverity.Warning,
                _ => MessageSeverity.Info,
            },
            ended.Activity.Source,
            EndedText(ended)));

        foreach (var failure in _playback.Profiles.Failures)
        {
            AddMessage(MessageSeverity.Warning, "Profiles", $"{Path.GetFileName(failure.Source)} was not loaded: {(failure.Diagnostics.Count > 0 ? failure.Diagnostics[0].ToString() : "unknown error")}");
        }
    }

    /// <summary>
    /// What Bluestone is doing: long-running work reports itself here, from any thread. Shared with the other view
    /// models (plugins, audio); a new log when none is passed in.
    /// </summary>
    public ActivityLog Activities { get; }

    /// <summary>The status line: the newest activity in progress, otherwise the latest message.</summary>
    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    /// <summary>True while <see cref="StatusText"/> describes an activity in progress.</summary>
    [ObservableProperty]
    public partial bool IsWorking { get; private set; }

    private void UpdateStatus()
    {
        var running = Activities.Running;
        if (running.Count > 0)
        {
            var current = running[^1];
            var progress = current.Progress is { } p ? string.Create(CultureInfo.InvariantCulture, $" ({p:0%})") : string.Empty;
            var others = running.Count > 1 ? string.Create(CultureInfo.InvariantCulture, $" (and {running.Count - 1} more)") : string.Empty;
            StatusText = current.Text + progress + others;
            IsWorking = true;
        }
        else
        {
            StatusText = Messages.Count > 0 ? Messages[^1].Text : string.Empty;
            IsWorking = false;
        }
    }

    // "Opening demo.bluestone…" that finished becomes "Opening demo.bluestone finished (120 ms)."; one that failed,
    // "Opening demo.bluestone failed: <problem>".
    internal static string EndedText(ActivityEndedEventArgs ended)
    {
        var what = ended.Activity.Text.TrimEnd('…', '.', ' ');
        if (ended.Outcome == ActivityOutcome.Failed)
        {
            return $"{what} failed: {ended.Text}";
        }

        return ended.HasSummary ? ended.Text : $"{what} finished ({Formatting.Duration(ended.Duration)}).";
    }

    public ObservableCollection<TrackViewModel> Tracks { get; } = [];

    public ObservableCollection<OutputOption> Outputs { get; } = [];

    public ObservableCollection<MessageItem> Messages { get; } = [];

    public ObservableCollection<MonitorEntry> MonitorEntries { get; } = [];

    public string? MonitorName => _monitor?.EndpointName;

    [ObservableProperty]
    public partial Project Project { get; private set; }

    /// <summary>
    /// The selected tracks, in selection order. The list view binds to this collection directly, so
    /// changes made here (select all, add track) are reflected in the UI and vice versa.
    /// </summary>
    public ObservableCollection<TrackViewModel> SelectedTracks { get; } = [];

    /// <summary>The inspector for <see cref="SelectedTracks"/>.</summary>
    public SelectionViewModel Selection { get; }

    /// <summary>The piano roll for the first selected track.</summary>
    public EditorViewModel Editor { get; }

    /// <summary>The clip selection and clip edits in the arrangement.</summary>
    public ArrangementViewModel Arrangement { get; }

    /// <summary>The arranger loop: its range, whether it loops, and the commands that change it.</summary>
    public ArrangerLoopViewModel Loop { get; }

    /// <summary>Gain and fades of the selected audio clip.</summary>
    public AudioClipViewModel AudioClip { get; }

    /// <summary>The selected clips' loop, for the inspector and the arranger's loop gestures.</summary>
    public ClipLoopViewModel ClipLoop { get; }

    /// <summary>Floating plugin editor windows: following the selection, pinning, and where their keys go. Null without plugin hosting.</summary>
    public PluginEditorWindows? EditorWindows { get; }

    /// <summary>The plugin host, when plugins are hosted.</summary>
    internal PluginDeviceHost? PluginHost => _plugins;

    /// <summary>The project file's folder, or null while the project is unsaved.</summary>
    internal string? ProjectDirectory => _session.FilePath is { } path ? Path.GetDirectoryName(path) : null;

    /// <summary>Group tracks: grouping the selection, membership, and folding.</summary>
    public GroupsViewModel Groups { get; }

    /// <summary>The semantic workspace: open views, where they are docked, and the Device View in use (ADR 0036).</summary>
    public WorkspaceViewModel Workspace { get; }

    /// <summary>The Browser palette: devices, plugins, racks, and hardware profiles.</summary>
    public BrowserViewModel Browser { get; }

    /// <summary>The Device View the musician used last: the one the Browser inserts into.</summary>
    public DeviceViewViewModel? DeviceView => Workspace.ActiveDeviceView;

    /// <summary>Where local view state is kept, or null to keep none (as in tests).</summary>
    public WorkspaceStore? LayoutStore { get; init; }

    /// <summary>The displays attached now, supplied by the window, so saved windows are put back where they can be seen.</summary>
    public Func<IReadOnlyList<ScreenArea>> Screens { get; set; } = () => [];

    /// <summary>Records where the windows are now, supplied by the window; runs before every layout save so the saved bounds are current.</summary>
    public Action RememberWindowBounds { get; set; } = () => { };

    /// <summary>The selected track's (or edited rack's) connections: the routing inspector.</summary>
    public ConnectionsViewModel Connections { get; }

    /// <summary>The project's racks: shared device chains.</summary>
    public RacksViewModel Racks { get; }

    /// <summary>The track-owned mixer console and its mandatory Master strip.</summary>
    public MixerConsoleViewModel MixerConsole { get; }

    /// <summary>The plugins view: scanned plugins, failures, and quarantined modules. Null when the host does not offer it.</summary>
    public PluginsViewModel? Plugins { get; init; }

    /// <summary>The devices chains can use: built-ins, and plugins as data (they run in worker processes).</summary>
    internal DeviceCatalog Devices => _playback.Devices;

    internal IUserInteraction UserInteraction => _ui;

    /// <summary>A device's status for its panel: a plugin's from its worker, otherwise from the catalog.</summary>
    internal DeviceStatus DeviceStatus(DeviceInstance device) =>
        _plugins?.StatusOf(device) is { } runtime
            ? new DeviceStatus(runtime.Text, runtime.NeedsAttention, runtime.CanRestart, runtime.CanOpenEditor, runtime.Hosting ?? string.Empty, runtime.Detail ?? string.Empty)
            {
                HasSidechain = runtime.HasSidechain,
                Editor = EditorWindows is { } windows && windows.IsOpen(device.Id)
                    ? new EditorWindowStatus(windows.IsPinned(device.Id), windows.SendsKeysToBluestone(device.Id), windows.IsHiddenByFollow(device.Id), windows.FollowsSelection)
                    {
                        CanRouteKeys = windows.CanRouteKeys(device.Id),
                        CanHide = windows.CanHide(device.Id),
                    }
                    : null,
            }
            : Presentation.DeviceStatus.Of(device, Devices);

    private string CrashMessage(PluginCrash crash)
    {
        var names = crash.Devices.Select(d => Project.FindDevice(d)?.Device.DisplayName ?? "A plugin").ToList();
        var what = crash.Reason switch
        {
            UnavailableReason.Hung => "stopped responding",
            UnavailableReason.ProtocolError => "misbehaved",
            _ => "crashed",
        };
        return names.Count == 1
            ? $"{names[0]}'s plugin process {what}. Bluestone kept running; Restart starts it again from its last saved state."
            : $"The plugin process shared by {string.Join(", ", names.Take(names.Count - 1))} and {names[^1]} {what}; all {names.Count} went down together. Restart on any of them starts them all again.";
    }

    /// <summary>Restarts a crashed, hung, or quarantined plugin device and restores its last saved state.</summary>
    internal async Task RestartDeviceAsync(DeviceId device)
    {
        if (_plugins is null)
        {
            return;
        }

        try
        {
            if (!await _plugins.RestartAsync(device))
            {
                AddMessage(MessageSeverity.Warning, "Plugins", "The plugin did not start again. Its settings are kept; try again, or remove the device.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AddMessage(MessageSeverity.Warning, "Plugins", $"The plugin could not be restarted: {ex.Message}");
        }

        SyncSelection();
    }

    /// <summary>Opens a plugin device's own editor in a window of its worker process.</summary>
    internal async Task OpenDeviceEditorAsync(DeviceId device)
    {
        if (_plugins is null)
        {
            return;
        }

        if (await (EditorWindows?.OpenAsync(device) ?? _plugins.OpenEditorAsync(device)) is { } problem)
        {
            AddMessage(MessageSeverity.Warning, "Plugins", $"The plugin's editor could not be opened: {problem}");
        }

        SyncSelection();
    }

    // Starts workers for plugin devices that need one and stops those whose device is gone. A failure is a message,
    // never a crash and never a fall-back to Bluestone's own process.
    private async Task SyncPluginsAsync()
    {
        if (_plugins is null)
        {
            return;
        }

        try
        {
            await _plugins.SyncAsync(Project);
            _playback.UseDevices(_plugins.Extend(DeviceCatalog.BuiltIn));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AddMessage(MessageSeverity.Warning, "Plugins", $"Plugins could not be started: {ex.Message}");
        }
    }

    private async Task OnPluginsChangedAsync()
    {
        await SyncPluginsAsync();
        SyncSelection();
        await RefreshAsync();
    }

    /// <summary>
    /// Changes the role of every selected track. A change that needs consent is asked about first; a refused one
    /// is explained and nothing changes. Clips, devices, automation, and routing are never discarded (ADR 0021).
    /// </summary>
    internal async Task ChangeRoleAsync(TrackRole role)
    {
        foreach (var track in SelectedTracks.Select(t => t.Id).ToList())
        {
            var plan = TrackRoleConversion.ForRoleChange(Project, track, role, Devices.Lookup);
            switch (plan.Outcome)
            {
                case RoleChangeOutcome.Refused:
                    AddMessage(MessageSeverity.Warning, "Track Role", plan.Message);
                    break;
                case RoleChangeOutcome.NeedsConfirmation:
                    if (await _ui.ConfirmAsync("Change Track Role", plan.Message, "Change", destructive: false))
                    {
                        Execute(TrackRoleCommands.SetRole(track, role, Devices.Lookup, confirmed: true));
                    }

                    break;
                case RoleChangeOutcome.Automatic:
                    Execute(TrackRoleCommands.SetRole(track, role, Devices.Lookup));
                    break;
            }
        }

        SyncSelection();
    }

    /// <summary>The tracks whose automation lanes are shown, so the arrangement can lay out its rows.</summary>
    [ObservableProperty]
    public partial IReadOnlySet<TrackId> ExpandedTracks { get; private set; } = new HashSet<TrackId>();

    /// <summary>The event list for the first selected track.</summary>
    public EventListViewModel EventList { get; }

    /// <summary>Plays notes from the computer keyboard, or null when the host does not offer it.</summary>
    public ComputerKeyboardViewModel? Keyboard { get; }

    public ObservableCollection<InputOption> Inputs { get; } = [InputOption.All];

    /// <summary>The first selected track, or null.</summary>
    public TrackViewModel? SelectedTrack => SelectedTracks.Count > 0 ? SelectedTracks[0] : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial string ProjectName { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial bool IsDirty { get; private set; }

    public string WindowTitle => $"{ProjectName}{(IsDirty ? " — edited" : string.Empty)} · Bluestone";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTransportRolling), nameof(IsRecordLampLit), nameof(PlayButtonText), nameof(TransportBeatsFlash))]
    public partial bool IsPlaying { get; private set; }

    [ObservableProperty]
    public partial long PlayheadTick { get; private set; }

    /// <summary>Whether a click in a ruler moves the playhead to the nearest grid line (⌘/Ctrl ignores it).</summary>
    [ObservableProperty]
    public partial bool IsPlayheadSnapEnabled { get; set; } = true;

    [ObservableProperty]
    public partial int TransportBeatCount { get; private set; } = 4;

    [ObservableProperty]
    public partial int TransportCurrentBeat { get; private set; } = 1;

    public ReadOnlyObservableCollection<TransportBeatSegment> TransportBeatSegments { get; }

    /// <summary>How many beats a passed beat lamp takes to fade out in <see cref="BeatLampStyle.Trail"/>.</summary>
    public const int TransportBeatTrailBeats = 3;

    /// <summary>How long a beat lamp takes to fade after its flash in <see cref="BeatLampStyle.Flash"/>.</summary>
    public static readonly TimeSpan TransportBeatFlashFade = TimeSpan.FromMilliseconds(450);

    private TimeSpan _transportBeatLength = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long a beat lamp takes to fade out: <see cref="TransportBeatTrailBeats"/> beats at the tempo and meter under the
    /// playhead for a trail, or <see cref="TransportBeatFlashFade"/> for a flash.
    /// </summary>
    [ObservableProperty]
    public partial TimeSpan TransportBeatFade { get; private set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>Whether a beat lamp flashes on its beat and fades at once (Flash while rolling) rather than holding lit.</summary>
    public bool TransportBeatsFlash => Display.BeatLamps == BeatLampStyle.Flash && IsTransportRolling;

    private void UpdateTransportBeatFade() =>
        TransportBeatFade = Display.BeatLamps == BeatLampStyle.Flash ? TransportBeatFlashFade : _transportBeatLength * TransportBeatTrailBeats;

    [ObservableProperty]
    public partial string PositionText { get; private set; } = "1.1.000";

    public string PositionAutomationName => IsCountingIn ? "Count-in in bars, beats, and ticks" : "Position in bars, beats, and ticks";

    [ObservableProperty]
    public partial string TimeText { get; private set; } = "0:00.000";

    [ObservableProperty]
    public partial string TempoText { get; private set; } = "120.0";

    [ObservableProperty]
    public partial string MeterText { get; private set; } = "4/4";

    [ObservableProperty]
    public partial string TimingText { get; private set; } = "Idle";

    [ObservableProperty]
    public partial string OutputsText { get; private set; } = string.Empty;

    public string PlayButtonText => IsTransportRolling ? "Stop" : "Play";

    public bool IsTransportRolling => IsPlaying || IsRecording || IsCountingIn;

    public bool IsRecordLampLit => IsRecording || IsCountingIn;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTransportRolling), nameof(IsRecordLampLit), nameof(PlayButtonText), nameof(TransportBeatsFlash))]
    public partial bool IsRecording { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTransportRolling), nameof(IsRecordLampLit), nameof(PlayButtonText), nameof(TransportBeatsFlash), nameof(PositionAutomationName))]
    public partial bool IsCountingIn { get; private set; }

    /// <summary>True for a moment after MIDI input arrives, for the activity indicator.</summary>
    [ObservableProperty]
    public partial bool HasInputActivity { get; private set; }

    /// <summary>
    /// Keys to show pressed on the piano roll, one bit per note number: the edited track's notes
    /// sounding at the playhead, and notes held down on MIDI inputs.
    /// </summary>
    [ObservableProperty]
    public partial UInt128 SoundingNotes { get; private set; }

    /// <summary>Notes of the take being recorded, for drawing live.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Application.Recording.RecordingNote> RecordingPreview { get; private set; } = [];

    /// <summary>Index of the track being recorded, or -1.</summary>
    [ObservableProperty]
    public partial int RecordingLane { get; private set; } = -1;

    /// <summary>The track armed for recording; when none is armed, recording goes to the selected track.</summary>
    [ObservableProperty]
    public partial TrackViewModel? ArmedTrack { get; private set; }

    [ObservableProperty]
    public partial bool IsMetronomeEnabled { get; set; }

    /// <summary>Click during playback as well as while recording.</summary>
    [ObservableProperty]
    public partial bool ClickWhilePlaying { get; set; }

    [ObservableProperty]
    public partial bool IsCountInEnabled { get; set; }

    /// <summary>Bars of count-in when <see cref="IsCountInEnabled"/>: 1 to <see cref="MaxCountInBars"/>.</summary>
    [ObservableProperty]
    public partial int CountInBars { get; set; } = 1;

    [ObservableProperty]
    public partial bool CountToDownbeat { get; set; }

    public const int MaxCountInBars = 16;

    /// <summary>The count-in lengths offered: 1 to <see cref="MaxCountInBars"/> bars.</summary>
    public IReadOnlyList<int> CountInBarChoices { get; } = Enumerable.Range(1, MaxCountInBars).ToArray();

    /// <summary>Replace what is under a take instead of merging with it.</summary>
    [ObservableProperty]
    public partial bool IsReplaceRecording { get; set; }

    /// <summary>Echo MIDI input to the armed or selected track's output.</summary>
    [ObservableProperty]
    public partial bool IsThruEnabled { get; set; } = true;

    [ObservableProperty]
    public partial InputOption? SelectedInput { get; set; } = InputOption.All;

    [ObservableProperty]
    public partial bool IsInspectorVisible { get; set; } = true;

    [ObservableProperty]
    public partial bool IsEditorVisible { get; set; } = true;

    [ObservableProperty]
    public partial LowerPane LowerPane { get; set; } = LowerPane.Devices;

    partial void OnIsInspectorVisibleChanged(bool value) => Workspace?.SyncInspector(value);

    /// <summary>Shows <paramref name="pane"/> in the detail region, opening the region if it is closed.</summary>
    internal void ShowDetail(LowerPane pane)
    {
        LowerPane = pane;
        IsEditorVisible = true;
    }

    partial void OnIsEditorVisibleChanged(bool value) => EventList.IsActive = value && LowerPane == LowerPane.EventList;

    partial void OnLowerPaneChanged(LowerPane value)
    {
        EventList.IsActive = IsEditorVisible && value == LowerPane.EventList;
        Workspace?.SyncTabs();
    }

    partial void OnIsMetronomeEnabledChanged(bool value) => ApplyMetronome();

    partial void OnClickWhilePlayingChanged(bool value) => ApplyMetronome();

    partial void OnIsThruEnabledChanged(bool value) => ApplyThru();

    partial void OnSelectedInputChanged(InputOption? value)
    {
        _playback.SelectInputs(value?.Id is { } id ? [id] : null);
        _ = RefreshAsync();
    }

    partial void OnCountInBarsChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, MaxCountInBars);
        if (clamped != value)
        {
            CountInBars = clamped;
        }
    }

    [RelayCommand]
    private void ToggleMetronome() => IsMetronomeEnabled = !IsMetronomeEnabled;

    [RelayCommand]
    private void ToggleCountIn() => IsCountInEnabled = !IsCountInEnabled;

    [RelayCommand]
    private void ToggleInspector() => IsInspectorVisible = !IsInspectorVisible;

    /// <summary>Shows a lower pane tab, or hides the pane if that tab is already showing.</summary>
    [RelayCommand]
    private void ShowPane(LowerPane pane)
    {
        if (IsEditorVisible && LowerPane == pane)
        {
            IsEditorVisible = false;
            return;
        }

        if (pane == LowerPane.Mixer)
        {
            Workspace.Show(Workspace.Mixer);
            return;
        }

        if (pane == LowerPane.Devices && Workspace.DetailDeviceView is null)
        {
            // Every Device View is collapsed, detached, or closed: dock one here, a collapsed one before one in its own window.
            var view = Workspace.Views.Where(v => v.Kind == WorkspaceViewKind.DeviceView).OrderBy(v => v.IsDetached).FirstOrDefault();
            if (view is null)
            {
                Workspace.NewDeviceView();
            }
            else
            {
                Workspace.Show(view);
            }
        }

        ShowDetail(pane);
    }

    [RelayCommand]
    private void ToggleEditor() => IsEditorVisible = !IsEditorVisible;

    public const double MinZoom = 2;
    public const double MaxZoom = 160;
    public const double ZoomStep = 1.25;

    /// <summary>How far the arrangement zooms, in pixels per quarter note.</summary>
    public static TimelineZoomLimits ArrangerZoomLimits { get; } = new(MinZoom, MaxZoom);

    /// <summary>Timeline scale in pixels per quarter note, shared by the menu, keys, and gestures.</summary>
    [ObservableProperty]
    public partial double Zoom { get; set; } = 40;

    /// <summary>
    /// Asks the arrangement's view to zoom by a factor around its anchor (the playhead when in view), or to show a range;
    /// only the view knows its width and scroll. Without a view, factors apply directly to <see cref="Zoom"/>.
    /// </summary>
    public event EventHandler<TimelineZoomRequest>? ArrangerZoomRequested;

    partial void OnZoomChanged(double value)
    {
        var clamped = ArrangerZoomLimits.Clamp(value);
        if (clamped != value)
        {
            Zoom = clamped;
        }
    }

    /// <summary>Multiplies the zoom by <paramref name="factor"/>, staying within range.</summary>
    public void ZoomBy(double factor) => Zoom = ArrangerZoomLimits.Clamp(Zoom * factor);

    [RelayCommand]
    private void ZoomIn() => RequestZoom(TimelineZoomRequest.By(ZoomStep));

    [RelayCommand]
    private void ZoomOut() => RequestZoom(TimelineZoomRequest.By(1 / ZoomStep));

    /// <summary>Shows the whole project (to the end of its last clip or automation point, or four bars when empty).</summary>
    [RelayCommand]
    private void ZoomToFit()
    {
        var sequence = Project.Sequence;
        var end = Math.Max(sequence.EndPosition.Value, 16L * sequence.Ppqn.TicksPerQuarterNote);
        RequestZoom(TimelineZoomRequest.Show(0, Quarters(end)));
    }

    /// <summary>Shows the selected clips (or, in the piano roll, the selected notes).</summary>
    [RelayCommand(CanExecute = nameof(HasZoomSelection))]
    private void ZoomToSelection()
    {
        var clips = Project.Sequence.Tracks.SelectMany(t => t.Clips).Where(c => Arrangement.SelectedClips.Contains(c.Id)).ToList();
        RequestZoom(clips.Count > 0
            ? TimelineZoomRequest.Show(Quarters(clips.Min(c => c.Start.Value)), Quarters(clips.Max(c => c.End.Value)), selection: true)
            : TimelineZoomRequest.Show(0, 0, selection: true));
    }

    private bool HasZoomSelection() => Arrangement.HasClipSelection || Editor.HasSelection;

    /// <summary>Shows the arranger loop's range.</summary>
    [RelayCommand(CanExecute = nameof(HasLoopRange))]
    private void ZoomToLoop()
    {
        if (Project.Loop.Range is { } range)
        {
            RequestZoom(TimelineZoomRequest.ShowLoop(Quarters(range.Start.Value), Quarters(range.End.Value)));
        }
    }

    private bool HasLoopRange() => Project.Loop.Range is not null;

    private double Quarters(long ticks) => ticks / (double)Project.Sequence.Ppqn.TicksPerQuarterNote;

    private void RequestZoom(TimelineZoomRequest request)
    {
        if (ArrangerZoomRequested is { } handler)
        {
            handler(this, request);
        }
        else if (request.Factor is { } factor)
        {
            ZoomBy(factor);
        }
    }

    /// <summary>Loads routes and outputs for the initial project.</summary>
    public Task InitializeAsync() => SyncAndRefreshAsync();

    /// <summary>Runs an edit. An edit the model refuses (it would break routing or hide content) changes nothing and is explained in a message.</summary>
    internal bool Execute(IProjectCommand command, IProjectCommand? prepareUndo = null)
    {
        try
        {
            return _session.Execute(command, prepareUndo);
        }
        catch (CommandRefusedException ex)
        {
            AddMessage(MessageSeverity.Warning, command.Label, ex.Message);

            // Controls bound two ways still show the refused value; show the project's again.
            SyncSelection();
            return false;
        }
    }

    /// <summary>The channel a track's output sends on, when it overrides the track's own.</summary>
    internal MidiChannel? RouteChannel(TrackId track) => TrackOutputs.Read(Project, track).Channel;

    internal void OnTrackLayoutChanged()
    {
        var expanded = Tracks.Where(t => t.IsAutomationExpanded && t.Lanes.Count > 0).Select(t => t.Id).ToHashSet();
        if (!expanded.SetEquals(ExpandedTracks))
        {
            ExpandedTracks = expanded;
        }
    }

    /// <summary>Replaces an automation lane's points as one undo step, e.g. after a point is dragged in the arrangement.</summary>
    public void SetAutomationPoints(TrackId track, AutomationLaneId lane, string label, IReadOnlyCollection<AutomationPoint> points) =>
        Execute(AutomationCommands.SetPoints(track, lane, label, points));

    /// <summary>Adds an automation lane to a track, on its route's channel or else its first channel, and shows its lanes.</summary>
    internal void AddAutomationLane(TrackViewModel track, AutomationOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        var channel = track.Route.Channel ?? Project.Sequence.FindTrack(track.Id)?.FirstChannel ?? MidiChannel.FromIndex(0);
        Execute(AutomationCommands.AddLane(track.Id, AutomationLane.Create(option.On(channel))));
        track.IsAutomationExpanded = true;
    }

    internal EndpointDescriptor? FindEndpoint(EndpointId id) => _outputDescriptors.FirstOrDefault(e => e.Id == id);

    internal DeviceProfile? FindProfile(string id) => _playback.Profiles.Find(id);

    /// <summary>Applies a routing change to every selected track as one undoable step.</summary>
    internal void ApplyToSelection(string label, Func<TrackOutput, TrackOutput> change)
    {
        var tracks = SelectedTracks.ToList();
        if (tracks.Count == 0)
        {
            return;
        }

        var commands = tracks.Select(t => ProjectCommands.SetTrackOutput(t.Id, change(TrackOutputs.Read(Project, t.Id))));
        Execute(ProjectCommands.Batch(tracks.Count == 1 ? label : $"{label} ({tracks.Count} Tracks)", commands));
    }

    /// <summary>Makes <paramref name="track"/> the only selected track.</summary>
    public void Select(TrackViewModel track)
    {
        ArgumentNullException.ThrowIfNull(track);
        Selection.SelectTrackScope();
        MixerConsole.SyncSelection();
        if (SelectedTracks.Count == 1 && SelectedTracks[0] == track)
        {
            return;
        }

        SelectedTracks.Clear();
        SelectedTracks.Add(track);
    }

    /// <summary>Moves the selection up or down; with <paramref name="extend"/>, adds the next track instead.</summary>
    public void SelectAdjacent(int delta, bool extend)
    {
        if (Tracks.Count == 0)
        {
            return;
        }

        // Rows folded away under a group are skipped.
        var shown = Tracks.Where(t => t.IsShown || SelectedTracks.Contains(t)).ToList();
        var anchor = SelectedTracks.Count > 0 ? SelectedTracks[^1] : null;
        var index = anchor is null ? (delta > 0 ? 0 : shown.Count - 1) : Math.Clamp(shown.IndexOf(anchor) + delta, 0, shown.Count - 1);
        var target = shown[index];
        if (extend)
        {
            if (!SelectedTracks.Contains(target))
            {
                SelectedTracks.Add(target);
            }
        }
        else
        {
            Select(target);
        }
    }

    /// <summary>Polls engine state for display. Called by a UI timer (about 30 Hz); never schedules MIDI.</summary>
    public void OnFrame()
    {
        var engine = _playback.Transport;
        var sequence = Project.Sequence;
        var tick = engine.Position;
        var loopWraps = engine.LoopWraps;
        IsPlaying = engine.State == TransportState.Playing;
        IsCountingIn = engine.IsCountingIn && engine.CountInUntil > TimeSpan.Zero;
        RefreshSignals(tick.Value, System.Diagnostics.Stopwatch.GetTimestamp());
        IsRecording = _playback.Recorder.IsRecording;
        if (IsRecording && _playback.Recorder.RecordingTrack is { } recording)
        {
            RecordingLane = Tracks.IndexOf(Tracks.FirstOrDefault(t => t.Id == recording)!);
            RecordingPreview = _playback.Recorder.Preview(tick, Project.Loop.Active);
        }
        else if (RecordingLane >= 0 || RecordingPreview.Count > 0)
        {
            RecordingLane = -1;
            RecordingPreview = [];
        }

        var received = _playback.Recorder.MessagesReceived;
        if (received != _lastInputCount)
        {
            _lastInputCount = received;
            _inputActivityFrames = 4;
        }

        HasInputActivity = _inputActivityFrames-- > 0;
        PlayheadTick = tick.Value;
        SoundingNotes = _playback.Recorder.HeldNotes
            | (IsPlaying && !IsCountingIn && Editor.Track is { } edited && IsAudible(sequence, edited) ? NotesAt(edited, tick.Value) : 0);
        var barBeat = sequence.MeterMap.ToBarBeatTick(tick);
        var meter = sequence.MeterMap.SignatureAt(tick);
        var tempo = sequence.TempoMap.TempoAt(tick);
        if (meter.TryGetTicksPerBeat(sequence.TempoMap.Ppqn, out var ticksPerBeat))
        {
            _transportBeatLength = TimeSpan.FromMicroseconds(
                (double)tempo.MicrosecondsPerQuarterNote * ticksPerBeat.Value / sequence.TempoMap.Ppqn.TicksPerQuarterNote);
            UpdateTransportBeatFade();
        }

        var displayPosition = barBeat;
        TransportBeatCount = meter.Numerator;
        var displayBeat = barBeat.Beat;
        if (IsCountingIn)
        {
            var now = engine.Clock.Now;
            if (!_wasCountingIn || _lastCountInDisplayGeneration != _countInDisplayGeneration)
            {
                var durationTicks = _countInDisplayBeatLength.Ticks * _countInDisplayBeatCount * _countInDisplayBars;
                _countInDisplayStartedAt = engine.CountInUntil - TimeSpan.FromTicks(durationTicks);
                _lastCountInBeatIndex = -1;
                _lastCountInDisplayGeneration = _countInDisplayGeneration;
            }

            var elapsed = now - _countInDisplayStartedAt;
            var elapsedTicks = Math.Max(0, elapsed.Ticks);
            var beatLengthTicks = _countInDisplayBeatLength.Ticks;
            var beatIndex = beatLengthTicks > 0 ? elapsedTicks / beatLengthTicks : 0;
            displayBeat = (int)(beatIndex % _countInDisplayBeatCount) + 1;
            var barIndex = (int)(beatIndex / _countInDisplayBeatCount);
            var displayBar = CountToDownbeat ? Math.Max(1, _countInDisplayBars - barIndex) : barIndex + 1;
            var displayTick = beatLengthTicks > 0 ? (elapsedTicks % beatLengthTicks) * _countInDisplayTicksPerBeat / beatLengthTicks : 0;
            displayPosition = new BarBeatTick(displayBar, displayBeat, displayTick);
            if (!_wasCountingIn || beatIndex != _lastCountInBeatIndex)
            {
                _transportBeatPulse++;
            }

            _lastCountInBeatIndex = beatIndex;
            TransportBeatCount = _countInDisplayBeatCount;
        }
        else
        {
            if (_wasCountingIn || barBeat.Bar != _lastTransportBeatBar || barBeat.Beat != _lastTransportBeat
                || tick.Value < _lastTransportTick || loopWraps != _lastTransportLoopWraps)
            {
                _transportBeatPulse++;
            }

            _lastCountInBeatIndex = -1;
        }

        _wasCountingIn = IsCountingIn;
        _lastTransportBeatBar = barBeat.Bar;
        _lastTransportBeat = barBeat.Beat;
        _lastTransportTick = tick.Value;
        _lastTransportLoopWraps = loopWraps;
        PositionText = Formatting.Position(displayPosition);
        TransportCurrentBeat = displayBeat;
        UpdateTransportBeatSegments(TransportBeatCount, displayBeat, _transportBeatPulse);
        TimeText = Formatting.Time(sequence.TempoMap.TimeAt(tick));
        TempoText = Formatting.Tempo(tempo);
        MeterText = meter.ToString();

        var stats = engine.SnapshotStatistics();
        TimingText = stats.Dispatched == 0
            ? "No messages sent yet"
            : string.Create(CultureInfo.InvariantCulture, $"{stats.Dispatched} sent · p95 ≤ {Formatting.Milliseconds(stats.Percentile(95))} · {stats.Late} late · {stats.Dropped} dropped");

        if (_monitor is not null)
        {
            foreach (var entry in _monitor.Drain())
            {
                MonitorEntries.Add(entry);
            }

            while (MonitorEntries.Count > MaxMonitorEntries)
            {
                MonitorEntries.RemoveAt(0);
            }
        }
    }

    private static ObservableCollection<TransportBeatSegment> CreateTransportBeatSegments(int count, int currentBeat, long pulse)
    {
        var segments = new ObservableCollection<TransportBeatSegment>();
        for (var beat = 1; beat <= Math.Min(count, 16); beat++)
        {
            segments.Add(new TransportBeatSegment(beat, beat == currentBeat, beat < currentBeat, beat == currentBeat ? pulse : 0));
        }

        return segments;
    }

    private void UpdateTransportBeatSegments(int count, int currentBeat, long pulse)
    {
        if (_transportBeatSegments.Count != Math.Min(count, 16))
        {
            _transportBeatSegments.Clear();
            foreach (var segment in CreateTransportBeatSegments(count, currentBeat, pulse))
            {
                _transportBeatSegments.Add(segment);
            }

            return;
        }

        foreach (var segment in _transportBeatSegments)
        {
            segment.SetPosition(segment.BeatNumber == currentBeat, segment.BeatNumber < currentBeat, pulse);
        }
    }

    /// <summary>The pitches of <paramref name="track"/>'s notes that sound at <paramref name="tick"/>, one bit per note number.</summary>
    internal static UInt128 NotesAt(Track track, long tick)
    {
        UInt128 notes = 0;
        foreach (var e in track.ArrangedEvents)
        {
            if (e.Position.Value > tick)
            {
                break;
            }

            if (e is NoteEvent note && note.EndPosition.Value > tick && note.Velocity.IsAudible)
            {
                notes |= UInt128.One << note.Note.Value;
            }
        }

        return notes;
    }

    private static bool IsAudible(Sequence sequence, Track track) => GroupTracks.Plays(sequence, track);

    public Task AutosaveAsync() => _session.AutosaveAsync();

    /// <summary>Asks about unsaved changes before the window closes. Returns false to keep it open.</summary>
    public async Task<bool> ConfirmCloseAsync() => await ResolveUnsavedChangesAsync();

    public void SeekTo(long tick)
    {
        var target = new Tick(Math.Max(0, tick));
        if (IsPlaying)
        {
            _playback.Seek(target);
        }
        else
        {
            _playback.Transport.Seek(target);
        }

        PlayheadTick = target.Value;
    }

    [RelayCommand]
    private async Task NewProjectAsync()
    {
        if (await ResolveUnsavedChangesAsync())
        {
            _playback.Stop();
            _session.New();
        }
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        if (await ResolveUnsavedChangesAsync() && await _ui.PickOpenFileAsync("Open Project", [FileFilters.Project]) is { } path)
        {
            await OpenProjectAsync(path);
        }
    }

    /// <summary>True for files Bluestone can open by dropping them on the window: projects and MIDI files.</summary>
    public static bool CanOpenFile(string path) => IsProject(path) || IsMidi(path);

    /// <summary>
    /// Opens a dropped project, or imports a dropped MIDI file, after resolving unsaved changes.
    /// </summary>
    public async Task OpenFileAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!CanOpenFile(path))
        {
            AddMessage(MessageSeverity.Warning, "Open", $"{Path.GetFileName(path)} is not a Bluestone project or MIDI file.");
            return;
        }

        if (!await ResolveUnsavedChangesAsync())
        {
            return;
        }

        if (IsProject(path))
        {
            await OpenProjectAsync(path);
        }
        else
        {
            await ImportMidiFileAsync(path);
        }
    }

    private static bool IsProject(string path) => HasExtension(path, FileFilters.Project);

    private static bool IsMidi(string path) => HasExtension(path, FileFilters.Midi);

    private static bool HasExtension(string path, FileFilter filter) =>
        filter.Extensions.Any(e => Path.GetExtension(path).Equals("." + e, StringComparison.OrdinalIgnoreCase));

    private Task OpenProjectAsync(string path) => RunActivityAsync("Open", $"Opening {Path.GetFileName(path)}…", async _ =>
    {
        _playback.Stop();
        var report = await _session.OpenAsync(path);
        if (report.RecoveredFromBackup)
        {
            AddMessage(MessageSeverity.Warning, "Open", $"The project file was damaged ({report.Problem}). Bluestone opened the backup copy; save to repair the file.");
        }

        if (report.RecoveryAvailable && await _ui.ConfirmAsync("Restore unsaved work?", "Bluestone found autosaved changes newer than this project. Restore them?", "Restore", destructive: false))
        {
            await _session.RestoreRecoveryAsync();
            AddMessage(MessageSeverity.Info, "Open", "Restored autosaved changes. Save to keep them.");
        }
    });

    [RelayCommand]
    private Task SaveAsync() => _session.FilePath is not { } file ? SaveAsAsync() : RunActivityAsync("Save", $"Saving {Path.GetFileName(file)}…", async _ =>
    {
        await CapturePluginStateAsync();
        await _session.SaveAsync();
    });

    // Plugins hold their own state while they run; it goes into the project before the project is written.
    private Task CapturePluginStateAsync() => _plugins?.CaptureAllAsync() ?? Task.CompletedTask;

    [RelayCommand]
    private async Task SaveAsAsync()
    {
        if (await _ui.PickSaveFileAsync("Save Project", ProjectName + ".bluestone", FileFilters.Project) is { } path)
        {
            await RunActivityAsync("Save", $"Saving {Path.GetFileName(path)}…", async _ =>
            {
                await CapturePluginStateAsync();
                await _session.SaveAsync(path);
            });
        }
    }

    [RelayCommand]
    private async Task ImportMidiAsync()
    {
        if (await ResolveUnsavedChangesAsync() && await _ui.PickOpenFileAsync("Import MIDI File", [FileFilters.Midi]) is { } path)
        {
            await ImportMidiFileAsync(path);
        }
    }

    private Task ImportMidiFileAsync(string path) => RunActivityAsync("Import", $"Importing {Path.GetFileName(path)}…", async activity =>
    {
        _playback.Stop();
        var report = await _session.ImportMidiAsync(path);
        ReportMidi("Import", report.ImportDiagnostics);
        activity.Complete($"Imported {Path.GetFileName(path)} with {_session.Project.Sequence.Tracks.Length} tracks. Choose an output for each track to hear it.");
    });

    [RelayCommand]
    private async Task ExportMidiAsync()
    {
        if (await _ui.PickSaveFileAsync("Export MIDI File", ProjectName + ".mid", FileFilters.Midi) is { } path)
        {
            await RunActivityAsync("Export", $"Exporting {Path.GetFileName(path)}…", async activity =>
            {
                ReportMidi("Export", await _session.ExportMidiAsync(path, _playback.Profiles));
                activity.Complete($"Exported {Path.GetFileName(path)}.");
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo() => _session.History.Undo();

    private bool CanUndo() => _session.History.CanUndo;

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo() => _session.History.Redo();

    private bool CanRedo() => _session.History.CanRedo;

    [RelayCommand]
    private async Task PlayPauseAsync()
    {
        if (_playback.Transport.State == TransportState.Playing)
        {
            StopTransport();
            return;
        }

        await RunAsync("Play", () => _playback.PlayAsync());
    }

    /// <summary>Stops; when already stopped, returns to the start.</summary>
    [RelayCommand]
    private void Stop()
    {
        if (_playback.Transport.State == TransportState.Playing)
        {
            StopTransport();
        }
        else
        {
            // A Play or Record still waiting for the engine does not start after this.
            _playback.CancelPendingStarts();
            SeekTo(0);
        }
    }

    /// <summary>The track a new take goes to: the armed track, else the first selected track.</summary>
    public TrackViewModel? RecordTarget => ArmedTrack ?? SelectedTrack;

    /// <summary>
    /// Starts recording on the armed (or selected) track: from a stop with the count-in, or punching in
    /// while playing. While recording, punches out and keeps playing.
    /// </summary>
    [RelayCommand]
    private async Task RecordAsync()
    {
        if (_playback.Recorder.IsRecording)
        {
            ReportTake(_playback.FinishRecording());
            return;
        }

        if (RecordTarget is not { } target)
        {
            AddMessage(MessageSeverity.Warning, "Record", "Add or select a track to record into.");
            return;
        }

        if (target.IsOffline)
        {
            AddMessage(MessageSeverity.Info, "Record", $"\"{target.Name}\" has no output, so you will not hear what you play. Choose an output in the inspector.");
        }

        var options = new RecordOptions(IsCountInEnabled ? CountInBars : 0, IsReplaceRecording);
        if (options.CountInBars > 0)
        {
            CaptureCountInDisplay(_playback.Transport.Position, options.CountInBars);
            _countInDisplayGeneration++;
        }

        await RunAsync("Record", () => _playback.RecordAsync(target.Id, options));
        ApplyThru();
        IsRecording = _playback.Recorder.IsRecording;
    }

    private void CaptureCountInDisplay(Tick start, int bars)
    {
        var sequence = Project.Sequence;
        var signature = sequence.MeterMap.SignatureAt(start);
        _countInDisplayBeatCount = signature.Numerator;
        _countInDisplayBars = bars;
        _countInDisplayTicksPerBeat = signature.TryGetTicksPerBeat(sequence.TempoMap.Ppqn, out var beatTicks)
            ? beatTicks.Value
            : sequence.TempoMap.Ppqn.TicksPerQuarterNote;
        var tempo = sequence.TempoMap.TempoAt(start);
        var beatLengthTicks = (long)tempo.MicrosecondsPerQuarterNote * 10 * _countInDisplayTicksPerBeat
            / sequence.TempoMap.Ppqn.TicksPerQuarterNote;
        _countInDisplayBeatLength = TimeSpan.FromTicks(beatLengthTicks);
    }

    /// <summary>Arms <paramref name="track"/> for recording, or disarms it if it is armed.</summary>
    public void ToggleArm(TrackViewModel track)
    {
        ArgumentNullException.ThrowIfNull(track);
        ArmedTrack = ArmedTrack == track ? null : track;
        foreach (var t in Tracks)
        {
            t.IsArmed = t == ArmedTrack;
        }

        ApplyThru();
    }

    [RelayCommand]
    private void ToggleArmSelected()
    {
        if (SelectedTrack is { } track)
        {
            ToggleArm(track);
        }
    }

    /// <summary>Sets the tempo at the playhead's tempo segment from text such as "96" or "132.5".</summary>
    public void CommitTempo(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var bpm) || bpm is < 10 or > 999)
        {
            OnPropertyChanged(nameof(TempoText));
            return;
        }

        var tempo = Project.Sequence.TempoMap;
        var at = tempo.Changes.Last(c => c.Position.Value <= PlayheadTick).Position;
        Execute(ProjectCommands.SetTempo(at, Tempo.FromBeatsPerMinute(bpm)));
        TempoText = Formatting.Tempo(Tempo.FromBeatsPerMinute(bpm));
    }

    /// <summary>Sets the time signature at the playhead's meter segment from text such as "3/4".</summary>
    public void CommitMeter(string text)
    {
        var parts = text.Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var numerator)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var denominator)
            || numerator is < 1 or > 32 || denominator is not (2 or 4 or 8 or 16)
            || !new TimeSignature(numerator, denominator).TryGetTicksPerBeat(Project.Sequence.Ppqn, out _))
        {
            OnPropertyChanged(nameof(MeterText));
            return;
        }

        var meter = Project.Sequence.MeterMap;
        var at = meter.Changes.Last(c => c.Position.Value <= PlayheadTick).Position;
        Execute(ProjectCommands.SetTimeSignature(at, new TimeSignature(numerator, denominator)));
    }

    internal void Audition(TrackId track, Domain.Midi.NoteNumber note, Domain.Midi.Velocity velocity) => _playback.Audition(track, note, velocity);

    internal void PlayKey(TrackId track, Domain.Midi.NoteNumber note, Domain.Midi.Velocity velocity) => _playback.PlayKey(track, note, velocity);

    internal void EndAudition() => _playback.EndAudition();

    private void StopTransport()
    {
        var recording = _playback.Recorder.IsRecording;
        var take = _playback.Stop();
        if (recording)
        {
            ReportTake(take);
        }
    }

    private void ReportTake(Application.Recording.RecordedTake? take)
    {
        IsRecording = false;
        RecordingPreview = [];
        RecordingLane = -1;
        if (take is null)
        {
            return;
        }

        var notes = take.Events.Count(e => e is NoteEvent);
        var others = take.Events.Length - notes;
        var name = Tracks.FirstOrDefault(t => t.Id == take.Track)?.Name ?? "the track";
        if (take.NotAdded is { } reason)
        {
            AddMessage(MessageSeverity.Warning, "Record", $"The take was not added to {name}: {reason}");
            return;
        }

        AddMessage(MessageSeverity.Info, "Record", take.Events.IsEmpty
            ? "Nothing was played, so the take was discarded."
            : string.Create(CultureInfo.InvariantCulture, $"Recorded {notes} note{(notes == 1 ? string.Empty : "s")}{(others > 0 ? $" and {others} other event{(others == 1 ? string.Empty : "s")}" : string.Empty)} on {name}."));

        // Recorded controllers on a target an automation lane controls are kept but do not play.
        if (Project.Sequence.FindTrack(take.Track) is { } track)
        {
            var replaced = take.Events.OfType<ChannelEvent>().Count(e => TrackRendering.Replaces(track, e, RouteChannel(track.Id)));
            if (replaced > 0)
            {
                AddMessage(MessageSeverity.Warning, "Record", string.Create(CultureInfo.InvariantCulture, $"{replaced} recorded event{(replaced == 1 ? " is" : "s are")} replaced by {name}'s automation lanes and will not play. Delete or clear the lane to hear them."));
            }
        }
    }

    private void ApplyMetronome()
    {
        var mode = !IsMetronomeEnabled ? MetronomeMode.Off : ClickWhilePlaying ? MetronomeMode.Always : MetronomeMode.WhileRecording;
        _playback.SetMetronome(new MetronomeSettings(mode));
    }

    private void ApplyThru()
    {
        _playback.SetThruTrack(IsThruEnabled ? (_playback.Recorder.RecordingTrack ?? RecordTarget?.Id) : null);
        Keyboard?.RefreshChannel();
    }

    private void SyncEditor()
    {
        var track = SelectedTrack is { } selected ? Project.Sequence.FindTrack(selected.Id) : null;
        Editor.Sync(track, SelectedTrack?.ColorIndex ?? 0);
    }

    [RelayCommand]
    private void ReturnToStart() => SeekTo(0);

    /// <summary>Raised each time Panic fires, from the button or its shortcut, so the view can flash its lamp.</summary>
    public event EventHandler? Panicked;

    [RelayCommand]
    private void Panic()
    {
        _playback.Panic();
        Panicked?.Invoke(this, EventArgs.Empty);
        AddMessage(MessageSeverity.Info, "Panic", "Sent All Notes Off, All Sound Off, and sustain off on every channel of every output.");
    }

    /// <summary>What <paramref name="track"/> sounds through, with its instrument's runtime status.</summary>
    internal TrackSound SoundOf(TrackId track)
    {
        var sound = TrackSound.Of(Project, track, Devices.Lookup);
        return sound.InstrumentDevices.Any(id => Project.FindDevice(id) is { } found && DeviceStatus(found.Device).NeedsAttention)
            ? sound with { IsInstrumentUnavailable = true }
            : sound;
    }

    /// <summary>Adds a hybrid track whose audio goes to the master, ready for an instrument (no role or routing to choose).</summary>
    [RelayCommand]
    private void AddTrack()
    {
        var track = Track.Create(string.Create(CultureInfo.InvariantCulture, $"Track {Project.Sequence.Tracks.Length + 1}"), TrackRole.Hybrid);
        Execute(TrackSetup.NewTrack(track, Devices.Lookup));
        if (Tracks.FirstOrDefault(t => t.Id == track.Id) is { } added)
        {
            Select(added);
        }
    }

    /// <summary>
    /// A Browser device dropped on the arrangement: a new, named track in empty space, or replacement of the target
    /// track's entire device chain. Plugin startup is checked before changing the project.
    /// </summary>
    public async Task<bool> DropDeviceAsync(DeviceDefinition definition, TrackId? target)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var generation = _session.Generation;
        var previousChain = target is { } existing ? Project.ChainOf(existing) : null;
        var device = DeviceInstance.Create(definition.ToReference());
        if (!await StageDeviceAsync(device, definition, "Drop Device", $"{definition.Name} was not loaded"))
        {
            return false;
        }

        var committed = false;
        try
        {
            IProjectCommand? prepareUndo = null;
            if (previousChain is not null && PluginHost is { } outgoing)
            {
                try
                {
                    prepareUndo = await outgoing.CaptureForUndoAsync(previousChain.Devices.Select(d => d.Id));
                }
                catch (PluginHostException ex)
                {
                    AddMessage(MessageSeverity.Warning, "Drop Device", $"The existing plugins' state could not be captured: {ex.Message}");
                    return false;
                }
            }

            if (_session.Generation != generation || (target is { } id
                && (Project.Sequence.FindTrack(id) is null || Project.ChainOf(id) != previousChain)))
            {
                AddMessage(MessageSeverity.Warning, "Drop Device", "The project or target chain changed while the device was loading. Drop it again to use the current target.");
                return false;
            }

            if (definition.Origin == DeviceOrigin.Plugin && PluginHost?.Hosts(definition.Id) != true)
            {
                AddMessage(MessageSeverity.Warning, "Drop Device", $"{definition.Name} is no longer available.");
                return false;
            }

            if (definition.Origin == DeviceOrigin.Plugin && PluginHost?.InstanceOf(device.Id)?.Status.State != PluginInstanceState.Running)
            {
                AddMessage(MessageSeverity.Warning, "Drop Device", $"{definition.Name} stopped before the drop could be committed. Try the drop again.");
                return false;
            }

            var track = target ?? TrackId.New();
            var command = target is not null
                ? DeviceCommands.ReplaceTrackDevices(track, device, Devices.Lookup)
                : ProjectCommands.Batch("New Track with Device",
                [
                    TrackSetup.NewTrack(new Track(track, definition.Name[..Math.Min(definition.Name.Length, Track.MaxNameLength)], [], role: TrackRole.Hybrid), Devices.Lookup),
                    DeviceCommands.InsertDevice(track, device, Devices.Lookup),
                ]);
            committed = Execute(command, prepareUndo);
            if (committed && Tracks.FirstOrDefault(t => t.Id == track) is { } selected)
            {
                Select(selected);
            }

            return committed;
        }
        finally
        {
            if (!committed && definition.Origin == DeviceOrigin.Plugin && PluginHost is { } host)
            {
                await host.UnstageAsync(device.Id);
            }
        }
    }

    internal async Task<bool> StageDeviceAsync(DeviceInstance device, DeviceDefinition definition, string action, string failure)
    {
        if (definition.Origin != DeviceOrigin.Plugin)
        {
            return true;
        }

        string? reason;
        var host = PluginHost;
        try
        {
            reason = host is not null
                ? await host.StageAsync(device)
                : $"{definition.Name} is not available here.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reason = ex.Message;
        }

        if (reason is null && host is not null)
        {
            if (!host.Hosts(definition.Id))
            {
                reason = $"{definition.Name} is no longer available.";
            }
            else if (host.InstanceOf(device.Id)?.Status.State != PluginInstanceState.Running)
            {
                reason = $"{definition.Name} stopped before it could be added.";
            }

            if (reason is not null)
            {
                await host.UnstageAsync(device.Id);
            }
        }

        if (reason is null)
        {
            return true;
        }

        AddMessage(MessageSeverity.Warning, action, $"{failure}: {reason}");
        return false;
    }

    [RelayCommand]
    private void SelectAllTracks()
    {
        foreach (var track in Tracks.Where(t => !SelectedTracks.Contains(t)).ToList())
        {
            SelectedTracks.Add(track);
        }
    }

    [RelayCommand]
    private void DuplicateTracks()
    {
        if (SelectedTracks.Count > 0)
        {
            Execute(ProjectCommands.DuplicateTracks([.. SelectedTracks.Select(t => t.Id)], Devices.Lookup));
        }
    }

    /// <summary>Mutes the selected tracks, or unmutes them if they are all muted.</summary>
    [RelayCommand]
    private void ToggleMute()
    {
        if (SelectedTracks.Count > 0)
        {
            Execute(ProjectCommands.SetMuted([.. SelectedTracks.Select(t => t.Id)], !SelectedTracks.All(t => t.IsMuted)));
        }
    }

    /// <summary>Solos the selected tracks, or unsolos them if they are all soloed.</summary>
    [RelayCommand]
    private void ToggleSolo()
    {
        if (SelectedTracks.Count > 0)
        {
            Execute(ProjectCommands.SetSoloed([.. SelectedTracks.Select(t => t.Id)], !SelectedTracks.All(t => t.IsSoloed)));
        }
    }

    [RelayCommand]
    private void PreviousBar() => MoveByBars(-1);

    [RelayCommand]
    private void NextBar() => MoveByBars(1);

    [RelayCommand]
    private void GoToEnd() => SeekTo(Project.Sequence.EndPosition.Value);

    /// <summary>Moves to the start of an adjacent bar. Going back from mid-bar first returns to the bar's start.</summary>
    private void MoveByBars(int bars)
    {
        var meter = Project.Sequence.MeterMap;
        var position = new Tick(PlayheadTick);
        var start = meter.BarStart(position);
        var bar = meter.ToBarBeatTick(start).Bar;
        var targetBar = bars < 0 && start < position ? bar : Math.Max(1, bar + bars);
        if (meter.TryGetTick(new BarBeatTick(targetBar, 1, 0), out var target))
        {
            SeekTo(target.Value);
        }
    }

    [RelayCommand]
    private async Task DeleteTracksAsync()
    {
        var tracks = SelectedTracks.Select(t => Project.Sequence.FindTrack(t.Id)).OfType<Track>().ToList();
        if (tracks.Count == 0)
        {
            return;
        }

        var events = tracks.Sum(t => t.Clips.OfType<NoteClip>().Sum(c => c.Content.Items.Length));
        var points = tracks.Sum(t => t.Automation.Sum(l => l.Points.Length));
        var trackIds = tracks.Select(t => t.Id).ToHashSet();
        var deletedGroups = tracks.Where(t => t.Role == TrackRole.Group).Select(t => t.Id).ToHashSet();
        var groupMembers = Project.Sequence.Tracks
            .Where(t => t.Group is { } group && deletedGroups.Contains(group))
            .Select(t => t.Id)
            .ToHashSet();
        var routesBeingRestored = Project.ParkedConnections
            .Where(connection => connection.Source.Kind == SignalNodeKind.Track && groupMembers.Contains(connection.Source.AsTrack()))
            .Select(connection => connection.Id)
            .ToHashSet();
        var incomingSends = Project.Connections.Concat(Project.ParkedConnections).Count(connection =>
            connection.Kind == SignalKind.Audio
            && connection.AudioPurpose == AudioRoutePurpose.Send
            && connection.Destination.Kind == SignalNodeKind.Track
            && trackIds.Contains(connection.Destination.AsTrack()));
        var subject = tracks.Count == 1 ? $"\"{tracks[0].Name}\"" : $"{tracks.Count} tracks";
        var contents = new List<string>();
        if (events > 0)
        {
            contents.Add($"{events} events");
        }

        if (points > 0)
        {
            contents.Add($"{points} automation points");
        }

        if (incomingSends > 0)
        {
            contents.Add($"{incomingSends} incoming send{(incomingSends == 1 ? string.Empty : "s")}");
        }

        var sendNotice = incomingSends > 0 ? " Deleting these tracks will also remove their incoming sends." : string.Empty;
        if (contents.Count > 0 && !await _ui.ConfirmAsync(
                tracks.Count == 1 ? "Delete track?" : "Delete tracks?",
                $"{subject} {(tracks.Count == 1 ? "has" : "have")} {string.Join(" and ", contents)}.{sendNotice} You can undo this.",
                "Delete",
                destructive: true))
        {
            return;
        }

        if (Execute(ProjectCommands.RemoveTracks([.. tracks.Select(t => t.Id)])))
        {
            if (deletedGroups.Count > 0)
            {
                WarnForParkedRoutes(routesBeingRestored, "Delete Group", deletedGroups.Count == 1 ? "Deleting the group" : "Deleting groups");
            }
        }
    }

    internal void WarnForParkedRoutes(IEnumerable<ConnectionId> routeIds, string source, string action)
    {
        var ids = routeIds.ToHashSet();
        // A track that moved into an outer group (a nested group was deleted) has its routes parked again on purpose.
        var remaining = Project.ParkedConnections
            .Where(connection => ids.Contains(connection.Id)
                && !(connection.Source.Kind == SignalNodeKind.Track && Project.Sequence.FindTrack(connection.Source.AsTrack())?.Group is not null))
            .ToList();
        if (remaining.Count == 0)
        {
            return;
        }

        var descriptions = remaining
            .Select(connection => $"{SignalRoutingValidator.Describe(Project, connection.Source)} → {SignalRoutingValidator.Describe(Project, connection.Destination)}")
            .Distinct()
            .ToList();
        var routes = string.Join(", ", descriptions.Take(3));
        var more = descriptions.Count > 3;
        var details = routes.Length == 0 ? string.Empty : $" ({routes}{(more ? ", …" : string.Empty)})";
        var count = remaining.Count;
        AddMessage(
            MessageSeverity.Warning,
            source,
            $"{action} succeeded, but {count} parked route{(count == 1 ? string.Empty : "s")} could not be restored and remain inactive{details}. No replacement route was created; resolve the destination conflict before reconnecting.");
    }

    /// <summary>Routes every track to the output shown in the inspector, except tracks in a group: they go through their group.</summary>
    [RelayCommand]
    private void UseOutputForAllTracks()
    {
        if (Selection.Output is not { Id: { } id, IsAvailable: true, IsMixed: false } || FindEndpoint(id) is not { } endpoint)
        {
            return;
        }

        var reference = Application.Routing.RouteResolver.ReferenceTo(endpoint);
        foreach (var track in Project.Sequence.Tracks.Where(t => t.Group is null))
        {
            Execute(ProjectCommands.SetTrackOutput(track.Id, TrackOutputs.Read(Project, track.Id) with { Endpoint = reference }));
        }
    }

    /// <summary>Sends the selected track's profile setup messages, asking first for anything that resets the instrument.</summary>
    [RelayCommand]
    private async Task InitializeInstrumentAsync()
    {
        if (SelectedTracks.Count != 1 || SelectedTrack is not { } track)
        {
            return;
        }

        await RunAsync("Initialize", async () =>
        {
            var sent = await _playback.InitializeInstrumentAsync(track.Id, template => _ui.ConfirmAsync(
                $"Send {template.Name}?",
                $"{template.Description ?? template.Name}\n\nThis resets settings on the instrument connected to \"{track.Output?.Name}\".",
                "Send",
                destructive: true));
            AddMessage(MessageSeverity.Info, "Initialize", string.Create(CultureInfo.InvariantCulture, $"Sent {sent} setup message{(sent == 1 ? string.Empty : "s")} to {track.Output?.Name}."));
        });
    }

    [RelayCommand]
    private void ClearMessages() => Messages.Clear();

    private void OnSessionChanged()
    {
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        _ = SyncAndRefreshAsync();
    }

    private async Task SyncAndRefreshAsync()
    {
        Project = _session.Project;
        SwitchWorkspace();
        ProjectName = Project.Name;
        IsDirty = _session.IsDirty;
        Loop.Sync();
        ZoomToLoopCommand.NotifyCanExecuteChanged();
        SyncTracks();
        SyncEditor();
        Arrangement.Sync();
        AudioClip.Sync(Project.Sequence, Arrangement.SelectedClips);
        ClipLoop.Sync();
        EditorWindows?.SyncHeaders();
        await SyncPluginsAsync();
        await RefreshAsync();
    }

    /// <summary>Re-resolves routes and outputs, then updates every track's routing display.</summary>
    private async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) != 0)
        {
            // A refresh is running; it goes round once more when it finishes, so it picks up the latest state.
            Volatile.Write(ref _refreshAgain, 1);
            return;
        }

        try
        {
            do
            {
                try
                {
                    await _playback.RefreshAsync();
                    foreach (var problem in _playback.OutputProblems)
                    {
                        AddMessage(MessageSeverity.Warning, "Outputs", problem);
                    }
                }
                catch (EndpointUnavailableException ex)
                {
                    AddMessage(MessageSeverity.Warning, "Outputs", ex.Message);
                }
            }
            while (Interlocked.Exchange(ref _refreshAgain, 0) != 0);
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }

        SyncOutputs();
        SyncInputs();
        SyncTracks();
        Keyboard?.RefreshChannel();
    }

    private void SyncInputs()
    {
        // Built-in buses are listed so they can be chosen, but "All MIDI Inputs" leaves them out.
        var available = _playback.InputEndpoints;
        var wanted = new List<InputOption> { InputOption.All };
        wanted.AddRange(available.Select(e => new InputOption(e.Id, e.DisplayName)));
        if (SelectedInput is { Id: not null } chosen && !wanted.Contains(chosen))
        {
            wanted.Add(chosen with { Name = $"{chosen.Name} (disconnected)" });
        }

        if (!wanted.SequenceEqual(Inputs))
        {
            var selected = SelectedInput;
            Inputs.Clear();
            foreach (var option in wanted)
            {
                Inputs.Add(option);
            }

            SelectedInput = Inputs.FirstOrDefault(o => o.Id == selected?.Id) ?? InputOption.All;
        }

        foreach (var problem in _playback.InputProblems)
        {
            AddMessage(MessageSeverity.Warning, "Inputs", problem);
        }
    }

    private void SyncOutputs()
    {
        _outputDescriptors = _endpoints.GetEndpoints(EndpointDirection.Output);
        Outputs.Clear();
        foreach (var endpoint in _outputDescriptors)
        {
            Outputs.Add(new OutputOption(endpoint.Id, endpoint.DisplayName, Describe(endpoint.Transport), true));
        }

        OutputsText = string.Create(CultureInfo.InvariantCulture, $"{Outputs.Count} output{(Outputs.Count == 1 ? string.Empty : "s")} available");
    }

    /// <summary>
    /// Reads a chain junction's audio level from the running engine (ADR 0037); null when audio is off or the junction is
    /// not watched. Set by the app; called on the UI thread.
    /// </summary>
    public Func<Guid, Bluestone.Audio.MeterReading?>? JunctionLevelSource { get; set; }

    /// <summary>Application-wide display preferences (Settings ▸ Display), such as where junction indicators sit.</summary>
    public DisplayViewModel Display { get; } = new();

    /// <summary>
    /// Tells the audio engine which junctions to measure: those the open Device Views show. Set by the app; called on
    /// the UI thread whenever that set changes, and once when set.
    /// </summary>
    public Action<IReadOnlyCollection<Guid>>? WatchJunctions
    {
        get;
        set
        {
            field = value;
            _watchedJunctions = [];
            UpdateWatchedJunctions();
        }
    }

    private HashSet<Guid> _watchedJunctions = [];
    private Func<Guid, Bluestone.Audio.MeterReading?>? _noLevels;
    private Func<TrackId, bool>? _liveHeld;

    // Every Device View's signal indicators, from the playing song, live input, and the engine's junction levels.
    private void RefreshSignals(long tick, long timestamp)
    {
        // During a count-in the transport plays but the song has not started: only live notes light the lamps.
        var playing = IsPlaying && !IsCountingIn ? _playback.Routing?.Graph : null;
        var levels = JunctionLevelSource ?? (_noLevels ??= _ => null);
        var mixerShown = MixerConsole.IsShown;
        foreach (var view in Workspace.DeviceViews)
        {
            view.Input.Levels.ClipHold = MixerConsole.ClipHold;
            for (var i = 0; i < view.Devices.Count; i++)
            {
                view.Devices[i].Output.Levels.ClipHold = MixerConsole.ClipHold;
            }

            view.RefreshSignals(playing, tick, _liveHeld ??= _playback.Live.HasHeldNotes, levels, timestamp);

            // The Out strip shares the Mixer's strip; while the Mixer is on screen its own refresh covers it.
            if (!mixerShown && IsShown(view))
            {
                if (view.OutStrip is { } strip)
                {
                    MixerConsole.RefreshMeter(strip, timestamp);
                }
                else if (view.OutMasterStrip is { } master)
                {
                    MixerConsole.RefreshMeter(master, timestamp);
                }
            }
        }
    }

    // A Device View is on screen when it is detached, or is the docked one in front of the detail region.
    private bool IsShown(DeviceViewViewModel view) =>
        view.Host is { IsDetached: true }
        || (view.Host is { IsDocked: true } host && host == Workspace.DetailDeviceView && IsEditorVisible && LowerPane == LowerPane.Devices);

    private void UpdateWatchedJunctions()
    {
        if (WatchJunctions is not { } watch)
        {
            return;
        }

        var keys = Workspace.DeviceViews.SelectMany(v => v.Junctions).Select(j => j.Key).Where(k => k != Guid.Empty).ToHashSet();
        if (!keys.SetEquals(_watchedJunctions))
        {
            _watchedJunctions = keys;
            watch(keys);
        }
    }

    private void SyncSelection()
    {
        Selection.Sync([.. SelectedTracks], [.. Outputs], _playback.Profiles);
        var single = SelectedTracks.Count == 1 ? SelectedTracks[0].Id : (TrackId?)null;
        Workspace.Sync(Project, single, Devices);
        var rack = Workspace.ActiveDeviceView?.Rack;
        Connections.Sync(Project, single, rack);
        Racks.Sync(Project, rack);
        Browser.Sync(Devices, Project, _playback.Profiles);
        MixerConsole.Sync(Project);
        foreach (var view in Workspace.DeviceViews)
        {
            view.SyncOutStrip();
        }

        UpdateWatchedJunctions();
        OnPropertyChanged(nameof(DeviceView));
    }

    /// <summary>Runs <paramref name="action"/> later on the UI thread.</summary>
    internal void Post(Action action) => _dispatcher.Post(action);

    /// <summary>Refreshes the device panels (for example, an editor window's pin or keyboard state).</summary>
    internal void RefreshDevicePanels() => SyncSelection();

    /// <summary>Refreshes the Device Views, Browser, routing inspector, racks, and mixer from the project.</summary>
    internal void SyncDeviceViews() => SyncSelection();

    /// <summary>
    /// Puts back the local view state saved for the open project, or the user's workspace defaults (ADR 0036). Detached windows
    /// whose display is missing come back as rail icons. Nothing here touches the project.
    /// </summary>
    public void RestoreLayout()
    {
        if (LayoutStore?.Load(_session.FilePath) is { } state)
        {
            ApplyLayout(state);
        }
    }

    /// <summary>
    /// Saves the local view state for the open project and as the user's defaults, with the windows' bounds as they are now.
    /// The project is not marked edited.
    /// </summary>
    public void SaveLayout()
    {
        if (LayoutStore is null)
        {
            return;
        }

        RememberWindowBounds();
        LayoutStore.Save(_workspacePath, CaptureLayout());
    }

    /// <summary>The current local view state.</summary>
    public WorkspaceState CaptureLayout() => Workspace.Capture(Browser.Capture());

    /// <summary>Applies saved local view state on the displays attached now.</summary>
    public void ApplyLayout(WorkspaceState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        Browser.Restore(state.Browser);
        Workspace.Restore(state, Screens());
    }

    /// <summary>
    /// Keeps view state with the project it belongs to: another project's state is saved before this one's is loaded, and a
    /// project saved under a new name takes its view state with it.
    /// </summary>
    private void SwitchWorkspace()
    {
        var project = _session.Project.Id;
        var path = _session.FilePath;
        if (project == _workspaceProject && path == _workspacePath)
        {
            return;
        }

        var opened = project != _workspaceProject;
        if (opened)
        {
            SaveLayout();
        }

        _workspaceProject = project;
        _workspacePath = path;
        if (!opened)
        {
            SaveLayout();
        }
        else if (LayoutStore?.Load(path) is { } state)
        {
            ApplyLayout(state);
        }
        else
        {
            // A project with no view state here: keep the layout, but not the other project's track bindings.
            ApplyLayout(CaptureLayout().AsDefaults());
        }
    }

    private static string Describe(EndpointTransport transport) => transport switch
    {
        EndpointTransport.Physical => "Hardware",
        EndpointTransport.Virtual => "Virtual port",
        EndpointTransport.Network => "Network",
        EndpointTransport.Software => "Software instrument",
        EndpointTransport.Test => "Built-in",
        _ => "MIDI output",
    };

    private void SyncTracks()
    {
        var tracks = Project.Sequence.Tracks;
        var selectedIds = SelectedTracks.Select(t => t.Id).ToHashSet();
        for (var i = Tracks.Count - 1; i >= 0; i--)
        {
            if (!tracks.Any(t => t.Id == Tracks[i].Id))
            {
                Tracks.RemoveAt(i);
            }
        }

        var outputs = Outputs.ToList();
        for (var i = 0; i < tracks.Length; i++)
        {
            var existing = Tracks.FirstOrDefault(t => t.Id == tracks[i].Id);
            if (existing is null)
            {
                existing = new TrackViewModel(this, tracks[i].Id);
                Tracks.Insert(Math.Min(i, Tracks.Count), existing);
            }
            else if (Tracks.IndexOf(existing) != i)
            {
                Tracks.Move(Tracks.IndexOf(existing), i);
            }

            existing.Sync(i + 1, tracks[i], _playback.Tracks.FirstOrDefault(r => r.Track == tracks[i].Id), outputs, SoundOf(tracks[i].Id));
        }

        Groups.Sync();

        if (ArmedTrack is { } armed && !Tracks.Contains(armed))
        {
            ArmedTrack = null;
        }

        for (var i = SelectedTracks.Count - 1; i >= 0; i--)
        {
            if (!Tracks.Contains(SelectedTracks[i]))
            {
                SelectedTracks.RemoveAt(i);
            }
        }

        if (SelectedTracks.Count == 0 && Tracks.Count > 0)
        {
            SelectedTracks.Add(Tracks[0]);
        }
        else
        {
            // Rows were updated in place; refresh the inspector (and the mixer, which shows with no track too).
            SyncSelection();
        }
    }

    private async Task<bool> ResolveUnsavedChangesAsync()
    {
        if (!_session.IsDirty || _session.Project.Sequence.Tracks.IsEmpty && _session.FilePath is null)
        {
            return true;
        }

        switch (await _ui.AskToSaveChangesAsync(ProjectName))
        {
            case UnsavedChangesChoice.Discard:
                return true;
            case UnsavedChangesChoice.Save:
                await SaveAsync();
                return !_session.IsDirty;
            default:
                return false;
        }
    }

    /// <summary>
    /// Runs long-running work as an activity: the status line shows <paramref name="text"/> while it runs, and Messages
    /// records how it ended. The work may complete the activity itself with a summary.
    /// </summary>
    private async Task RunActivityAsync(string source, string text, Func<RunningActivity, Task> action)
    {
        using var activity = Activities.Begin(source, text);
        try
        {
            await action(activity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ProjectFormatException or SmfFormatException or EndpointUnavailableException or InvalidOperationException)
        {
            activity.Fail(ex.Message);
        }
    }

    private async Task RunAsync(string source, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ProjectFormatException or SmfFormatException or EndpointUnavailableException or InvalidOperationException)
        {
            AddMessage(MessageSeverity.Error, source, ex.Message);
        }
    }

    private void ReportMidi(string source, IEnumerable<SmfDiagnostic> diagnostics)
    {
        foreach (var d in diagnostics)
        {
            AddMessage(d.Severity == SmfDiagnosticSeverity.Warning ? MessageSeverity.Warning : MessageSeverity.Info, source, d.ToString());
        }
    }

    /// <summary>Reports a computer-keyboard input ordering warning in the bounded messages list.</summary>
    public void ReportKeyboardOrderingWarning(string text) => AddMessage(MessageSeverity.Warning, "Computer keyboard", text);

    internal void AddMessage(MessageSeverity severity, string source, string text)
    {
        Messages.Add(new MessageItem(severity, source, text));
        while (Messages.Count > MaxMessages)
        {
            Messages.RemoveAt(0);
        }
    }

    /// <summary>
    /// Releases held keys, unloads plugins, and stops playback. Nothing after the first await comes back to the UI
    /// thread: the desktop app waits for this on the UI thread while quitting, so a continuation posted there would
    /// never run.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Keyboard?.ReleaseAll();
        _monitor?.Dispose();
        if (_plugins is not null)
        {
            await _plugins.DisposeAsync().ConfigureAwait(false);
        }

        await _playback.DisposeAsync().ConfigureAwait(false);
    }
}
