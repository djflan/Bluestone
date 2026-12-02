using System.Collections.Concurrent;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Domain.Devices;

namespace Bluestone.Presentation;

/// <summary>
/// Floating plugin editor windows, as workspace state (never saved in the project or in a plugin's state). With
/// "Floating plugin windows follow the selected track" on, an editor that is not pinned is hidden (its window only: the
/// editor, the instance, and its state stay) while its track (or the chain the Device View shows) is not selected, and
/// comes back when it is. A pinned editor stays. While the global computer keyboard is enabled, editors send keys to
/// Bluestone where supported. The header and device panel reflect the same global keyboard state; pinning remains per editor.
/// </summary>
/// <remarks>
/// Requests to a worker are serialized per device and coalesced (the latest wanted visibility or header wins), so rapid
/// selection changes never pile up requests. Keys forwarded from an editor are tracked while held; switching keys back to the
/// plugin, hiding or closing the editor, or losing its worker releases them, so a computer-keyboard note never hangs.
/// </remarks>
public sealed class PluginEditorWindows
{
    private readonly MainViewModel _owner;
    private readonly IPluginEditorHost _host;
    private readonly IUiDispatcher _dispatcher;
    private readonly bool _keyRoutingSupported;
    private readonly Dictionary<DeviceId, EditorState> _states = [];
    private readonly ConcurrentDictionary<DeviceId, long> _keyEpochs = [];
    private readonly Dictionary<Task<bool>, List<(DeviceId Device, PendingKeyboardInput Input)>> _acceptedPending = [];
    private readonly HashSet<Task<bool>> _overflowedAccepted = [];
    private int _acceptedPendingCount;
    private bool _acceptedOverflowReported;
    private long _routingGeneration;
    private uint? _routingTimeBarrier;
    private bool _applyingEditorInput;

    internal PluginEditorWindows(MainViewModel owner, IPluginEditorHost host, IUiDispatcher dispatcher, bool? keyRoutingSupported = null)
    {
        _owner = owner;
        _host = host;
        _dispatcher = dispatcher;
        _keyRoutingSupported = keyRoutingSupported ?? KeyRoutingSupported;
        if (owner.Keyboard is { } keyboard)
        {
            keyboard.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ComputerKeyboardViewModel.IsEnabled))
                {
                    if (!_applyingEditorInput && keyboard.InputTimestampSource is { } timestamp)
                    {
                        AdvanceRoutingBarrier(timestamp());
                    }

                    Interlocked.Increment(ref _routingGeneration);
                    KeyboardChanged();
                }
                else if (e.PropertyName == nameof(ComputerKeyboardViewModel.IsSounding) && !keyboard.IsSounding)
                {
                    foreach (var state in _states.Values)
                    {
                        ReleaseHeld(state);
                    }
                }
            };
        }

        host.EditorKeyPressed += (_, e) => PostKey(e.Device, e.Key, e.Stamp);
        host.EditorGlobalInputAccepted += (_, e) =>
            PostAcceptedInput(e.Device, new PendingKeyboardInput(e.Stamp, e.IsCaps, e.IsOn), e.Opened);
        host.EditorButtonClicked += (_, e) =>
        {
            if (e.Button != PluginEditorButton.Keys)
            {
                dispatcher.Post(() => OnButton(e.Device, e.Button, e.On));
            }
        };
        host.StatusChanged += (_, device) => dispatcher.Post(() => OnStatusChanged(device));
        host.HostingChanged += (_, _) => dispatcher.Post(() =>
        {
            SelectionChanged();
            SyncHeaders();
            _owner.RefreshDevicePanels();
        });
    }

    /// <summary>A key from an editor whose keys go to Bluestone (or a release for one it held), on the UI thread.</summary>
    public event EventHandler<PluginEditorKey>? KeyForwarded;

    /// <summary>Whether this platform can send an editor's keys to Bluestone.</summary>
    public static bool KeyRoutingSupported => PluginDeviceHost.EditorKeyRoutingSupported;

    /// <summary>Whether unpinned editors follow the selection (a plugin setting).</summary>
    public bool FollowsSelection => _host.EditorsFollowSelection;

    public bool IsOpen(DeviceId device) => _host.IsEditorOpen(device);

    public bool IsPinned(DeviceId device) => _states.TryGetValue(device, out var state) && state.Pinned;

    /// <summary>Updates theme-derived colors and glow for every open native editor header.</summary>
    public PluginEditorHeaderStyle HeaderStyle
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                SyncHeaders();
            }
        }
    }

    public bool SendsKeysToBluestone(DeviceId device) => _owner.Keyboard?.IsEnabled == true;

    /// <summary>Whether this device's editor can be hidden (a plugin-owned window may refuse; it then stays open).</summary>
    public bool CanHide(DeviceId device) => !_states.TryGetValue(device, out var state) || !state.CannotHide;

    /// <summary>Whether this device's editor can send its keys to Bluestone (the system can, and the editor did not refuse).</summary>
    public bool CanRouteKeys(DeviceId device) => _keyRoutingSupported && (!_states.TryGetValue(device, out var state) || !state.KeysUnsupported);

    /// <summary>Whether the editor is hidden because its track is not selected.</summary>
    public bool IsHiddenByFollow(DeviceId device) => _states.TryGetValue(device, out var state) && state.Applied == false && IsOpen(device);

    /// <summary>Pins or unpins one device's editor: a pinned editor stays visible whatever is selected.</summary>
    public void SetPinned(DeviceId device, bool pinned)
    {
        State(device).Pinned = pinned;
        SelectionChanged();
        SyncHeaders();
        _owner.RefreshDevicePanels();
    }

    /// <summary>
    /// Sets the global computer keyboard state, and waits for this editor's current routing request.
    /// </summary>
    public async Task<bool> SetKeysToBluestoneAsync(DeviceId device, bool toBluestone)
    {
        if (_owner.Keyboard is not { } keyboard)
        {
            return false;
        }

        var state = State(device);
        if (keyboard.IsEnabled != toBluestone)
        {
            if (keyboard.InputTimestampSource is { } timestamp)
            {
                var result = keyboard.ToggleFromInput();
                if (result != KeyboardTimelineResult.Applied)
                {
                    RecoverTimelineFailure(keyboard, result, timestamp());
                    return false;
                }
            }
            else
            {
                keyboard.IsEnabled = toBluestone;
            }
        }
        else
        {
            QueueKeyboard(device, state);
        }

        await state.KeyboardWork;
        return !IsOpen(device) || (!state.KeyboardFailed && (!toBluestone || (CanRouteKeys(device) && state.KeyboardApplied == true)));
    }

    /// <summary>Opens a device's editor and applies the global keyboard state and its visibility.</summary>
    public async Task<string?> OpenAsync(DeviceId device)
    {
        var state = State(device);
        var previousGeneration = _host.EditorGenerationOf(device);
        state.InvalidatedGeneration = previousGeneration;
        state.Opening = true;
        state.OpeningGeneration = 0;
        ReleaseHeld(state);
        state.KeyboardGeneration++;
        state.RequestGeneration++;
        state.KeyboardBusy = false;
        state.KeyboardWork = Task.CompletedTask;
        state.Busy = false;
        state.HeaderBusy = false;
        state.KeyboardApplied = null;
        state.KeyboardFailed = false;
        state.KeysUnsupported = false;
        ForgetHeader(state);
        state.NoHeader = false;
        long generation = 0;
        string? problem;
        try
        {
            var opening = _host.OpenEditorAsync(device);
            generation = _host.EditorGenerationOf(device);
            state.OpeningGeneration = generation;
            problem = await opening;
            DrainSettledAcceptedInputs();
        }
        catch
        {
            DrainSettledAcceptedInputs();
            FinishOpening(device, state, generation, failed: true);
            throw;
        }

        if (problem is not null)
        {
            FinishOpening(device, state, generation, failed: true);
            return problem;
        }

        if (generation == 0 || state.OpeningGeneration != generation || _host.EditorGenerationOf(device) != generation || !IsOpen(device))
        {
            FinishOpening(device, state, generation, failed: true);
            return "The editor closed or was replaced while opening.";
        }

        // Opening an editor that is hidden (its track not selected) brings it back; a new window starts shown.
        state.Opening = false;
        state.OpeningGeneration = 0;
        state.Applied = true;
        QueueKeyboard(device, state);
        await state.KeyboardWork;
        Want(device, state, true);
        // A window that was opened again, or newly, shows its header once told.
        ForgetHeader(state);
        state.NoHeader = false;
        SyncHeaders();
        _owner.RefreshDevicePanels();
        return null;
    }

    private void FinishOpening(DeviceId device, EditorState state, long generation, bool failed)
    {
        if (!state.Opening || state.OpeningGeneration != generation)
        {
            return;
        }

        state.Opening = false;
        state.OpeningGeneration = 0;
        if (failed && state.InvalidatedGeneration != 0 && _host.EditorGenerationOf(device) == state.InvalidatedGeneration)
        {
            state.KeysUnsupported = true;
            _owner.AddMessage(MessageSeverity.Warning, "Plugins", "The editor reopen failed; its previous input generation cannot be trusted. Reopen the editor again to restore keyboard routing.");
        }

        QueueKeyboard(device, state);
        SyncHeaders();
    }

    private void PostKey(DeviceId device, PluginEditorKey key, PluginEditorInputStamp stamp)
    {
        var routingGeneration = Interlocked.Read(ref _routingGeneration);
        var keyEpoch = _keyEpochs.GetOrAdd(device, 0);
        _dispatcher.Post(() =>
        {
            if (stamp.Generation > 0 && stamp.Generation == _host.EditorGenerationOf(device)
                && (!_states.TryGetValue(device, out var state) || stamp.Generation != state.InvalidatedGeneration)
                && routingGeneration == Interlocked.Read(ref _routingGeneration)
                && _keyEpochs.GetValueOrDefault(device) == keyEpoch
                && (!key.Down || _routingTimeBarrier is not { } barrier || unchecked((int)(stamp.Time - barrier)) > 0))
            {
                OnKey(device, key, stamp.Time);
            }
        });
    }

    private void PostAcceptedInput(DeviceId device, PendingKeyboardInput input, Task<bool> opened)
    {
        _dispatcher.Post(() =>
        {
            DrainSettledAcceptedInputs();
            if (opened.IsCompleted)
            {
                if (opened.IsCompletedSuccessfully && opened.Result)
                {
                    ApplyKeyboardInput(device, input);
                }

                return;
            }

            if (_overflowedAccepted.Contains(opened))
            {
                return;
            }

            var first = !_acceptedPending.TryGetValue(opened, out var pending);
            if (_acceptedPendingCount == ComputerKeyboardViewModel.TimestampedHistoryCapacity
                || (first && _acceptedPending.Count == ComputerKeyboardViewModel.TimestampedHistoryCapacity))
            {
                if (!_acceptedOverflowReported)
                {
                    _acceptedOverflowReported = true;
                    StopHeldNotes();
                    _owner.AddMessage(MessageSeverity.Warning, "Computer keyboard", "Editor input overflowed while opening; input was lost. Verify Caps Lock and the keyboard state.");
                }

                if (!first)
                {
                    _acceptedPendingCount -= pending!.Count;
                    pending.Clear();
                    _overflowedAccepted.Add(opened);
                }

                return;
            }

            if (first)
            {
                pending = [];
                _acceptedPending.Add(opened, pending);
            }

            pending!.Add((device, input));
            _acceptedPendingCount++;
        });
    }

    private void DrainSettledAcceptedInputs()
    {
        foreach (var opened in _acceptedPending.Keys.Where(task => task.IsCompleted).ToArray())
        {
            DrainAcceptedInputs(opened);
        }
    }

    private void DrainAcceptedInputs(Task<bool> opened)
    {
        if (!_acceptedPending.Remove(opened, out var pending))
        {
            return;
        }

        _acceptedPendingCount -= pending.Count;
        _overflowedAccepted.Remove(opened);
        _acceptedOverflowReported = false;
        if (opened.IsCompletedSuccessfully && opened.Result)
        {
            foreach (var (device, input) in pending)
            {
                ApplyKeyboardInput(device, input);
            }
        }
    }

    private void ApplyKeyboardInput(DeviceId device, PendingKeyboardInput input)
    {
        if (_owner.Keyboard is not { } keyboard)
        {
            return;
        }

        KeyboardTimelineResult result;
        _applyingEditorInput = true;
        try
        {
            result = input.IsCaps
                ? keyboard.ObserveCapsLock(input.On, input.Stamp.Time, CapsLockObservationKind.Event)
                : keyboard.ToggleAt(input.Stamp.Time);
        }
        finally
        {
            _applyingEditorInput = false;
        }

        if (result != KeyboardTimelineResult.Applied)
        {
            RecoverTimelineFailure(keyboard, result, keyboard.InputTimestampSource?.Invoke() ?? input.Stamp.Time);
            if (!input.IsCaps)
            {
                ForgetHeader(State(device));
            }

            SyncHeaders();
            return;
        }

        AdvanceRoutingBarrier(input.Stamp.Time);
        if (!input.IsCaps)
        {
            ForgetHeader(State(device));
            SyncHeaders();
        }
    }

    private void RecoverTimelineFailure(ComputerKeyboardViewModel keyboard, KeyboardTimelineResult result, uint timestamp)
    {
        StopHeldNotes();
        AdvanceRoutingBarrier(timestamp);
        // Desktop normally reports and resets synchronously. Headless callers need their own recovery.
        if (keyboard.TimelineStatus != KeyboardTimelineResult.Applied)
        {
            _owner.AddMessage(MessageSeverity.Warning, "Computer keyboard", $"Input was not applied ({result}); keyboard ordering was reset. Ordering after reset may be degraded; verify Caps Lock and try again.");
            keyboard.ResetTimestampedHistory(_routingTimeBarrier ?? timestamp, keyboard.ObservedCapsLock, keyboard.IsEnabled);
        }
    }

    private void AdvanceRoutingBarrier(uint timestamp)
    {
        if (_routingTimeBarrier is not { } barrier || unchecked((int)(timestamp - barrier)) > 0)
        {
            _routingTimeBarrier = timestamp;
        }
    }

    private void StopHeldNotes()
    {
        _owner.Keyboard?.ReleaseAll();
        foreach (var state in _states.Values)
        {
            ReleaseHeld(state);
        }
    }

    /// <summary>
    /// What the header on a device's editor window shows: whether the device is bypassed, whether the editor is pinned
    /// (only while editors follow the selection), and the global computer keyboard state.
    /// </summary>
    public PluginEditorHeader HeaderOf(DeviceId device, bool bypassed)
    {
        _states.TryGetValue(device, out var state);
        return new PluginEditorHeader(
            bypassed ? PluginEditorButtonState.On : PluginEditorButtonState.Off,
            !FollowsSelection ? PluginEditorButtonState.Hidden : state?.Pinned == true ? PluginEditorButtonState.On : PluginEditorButtonState.Off,
            _owner.Keyboard is null ? PluginEditorButtonState.Unavailable : _owner.Keyboard.IsEnabled ? PluginEditorButtonState.On : PluginEditorButtonState.Off,
            HeaderStyle);
    }

    private void KeyboardChanged()
    {
        foreach (var (device, state) in _states.ToArray())
        {
            if (_owner.Keyboard?.IsEnabled != true)
            {
                ReleaseHeld(state);
            }

            QueueKeyboard(device, state);
        }

        SyncHeaders();
        _owner.RefreshDevicePanels();
    }

    private void QueueKeyboard(DeviceId device, EditorState state)
    {
        if (state.KeyboardBusy || state.Opening || !IsOpen(device) || !_keyRoutingSupported)
        {
            return;
        }

        state.KeyboardBusy = true;
        state.KeyboardWork = ApplyKeyboardAsync(device, state, state.KeyboardGeneration);
    }

    private async Task ApplyKeyboardAsync(DeviceId device, EditorState state, int workGeneration)
    {
        try
        {
            while (workGeneration == state.KeyboardGeneration && IsOpen(device) && !state.Opening)
            {
                var wanted = _owner.Keyboard?.IsEnabled == true && !state.KeysUnsupported;
                if (state.KeyboardApplied == wanted)
                {
                    break;
                }

                var generation = state.KeyboardGeneration;
                bool applied;
                if (wanted)
                {
                    AdvanceKeyEpoch(device);
                }

                try
                {
                    applied = await _host.SetEditorKeyboardAsync(device, wanted);
                }
                catch (OperationCanceledException)
                {
                    if (generation != state.KeyboardGeneration)
                    {
                        continue;
                    }

                    state.KeyboardFailed = true;
                    state.KeyboardApplied = null;
                    if (wanted)
                    {
                        AdvanceKeyEpoch(device);
                        ReleaseHeld(state);
                    }

                    _owner.AddMessage(
                        MessageSeverity.Warning,
                        "Plugins",
                        wanted
                            ? "The editor keyboard routing request was cancelled; its key destination could not be confirmed. Try toggling computer-keyboard MIDI again."
                            : "The request to return editor keys to the plugin was cancelled; their destination could not be confirmed. Try toggling computer-keyboard MIDI again.");
                    if (wanted != (_owner.Keyboard?.IsEnabled == true && !state.KeysUnsupported))
                    {
                        continue;
                    }

                    break;
                }
                catch
                {
                    if (generation == state.KeyboardGeneration)
                    {
                        state.KeyboardFailed = true;
                        state.KeyboardApplied = null;
                        if (wanted)
                        {
                            AdvanceKeyEpoch(device);
                            ReleaseHeld(state);
                        }
                    }

                    throw;
                }
                finally
                {
                    if (generation == state.KeyboardGeneration)
                    {
                        if (!wanted)
                        {
                            // The worker may have switched destinations, so a held key-up might never reach us.
                            AdvanceKeyEpoch(device);
                            ReleaseHeld(state);
                        }
                    }
                }

                if (generation != state.KeyboardGeneration || !IsOpen(device))
                {
                    continue;
                }

                if (!applied)
                {
                    state.KeyboardFailed = true;
                    if (wanted)
                    {
                        AdvanceKeyEpoch(device);
                        ReleaseHeld(state);
                    }

                    if (wanted != (_owner.Keyboard?.IsEnabled == true && !state.KeysUnsupported))
                    {
                        state.KeyboardApplied = null;
                        continue;
                    }

                    if (wanted && _owner.Keyboard?.IsEnabled == true)
                    {
                        state.KeysUnsupported = true;
                        state.KeyboardApplied = null;
                        _owner.AddMessage(MessageSeverity.Info, "Plugins", "This plugin's editor could not confirm sending its keys to Bluestone on this system.");
                        continue;
                    }
                    else
                    {
                        state.KeyboardApplied = null;
                        if (!wanted)
                        {
                            _owner.AddMessage(MessageSeverity.Info, "Plugins", "Could not confirm that the editor returned its keys to the plugin; try toggling computer-keyboard MIDI again.");
                        }
                    }

                    break;
                }

                state.KeyboardFailed = false;
                state.KeyboardApplied = wanted;
            }
        }
        finally
        {
            if (workGeneration == state.KeyboardGeneration)
            {
                state.KeyboardBusy = false;
            }

            _owner.RefreshDevicePanels();
        }
    }

    /// <summary>Shows each open editor's state in the header on its window. Call when the project or a choice changes.</summary>
    public void SyncHeaders()
    {
        foreach (var chain in _owner.Project.Chains)
        {
            foreach (var device in chain.Devices)
            {
                if (IsOpen(device.Id))
                {
                    WantHeader(device.Id, State(device.Id), HeaderOf(device.Id, device.IsBypassed));
                }
            }
        }
    }

    /// <summary>Shows or hides each open, unpinned editor for the current selection. Call when the selection changes.</summary>
    public void SelectionChanged()
    {
        var relevant = RelevantDevices();
        foreach (var chain in _owner.Project.Chains)
        {
            foreach (var device in chain.Devices)
            {
                if (!IsOpen(device.Id))
                {
                    continue;
                }

                var state = State(device.Id);
                var visible = !FollowsSelection || state.Pinned || state.CannotHide || relevant.Contains(device.Id);
                if (!visible)
                {
                    ReleaseHeld(state);
                }

                Want(device.Id, state, visible);
            }
        }
    }

    // The devices whose editors belong with the selection: those on selected tracks, and those in the chain the Device View shows.
    private HashSet<DeviceId> RelevantDevices()
    {
        var project = _owner.Project;
        var tracks = _owner.SelectedTracks.Select(t => t.Id).ToHashSet();
        var shown = _owner.DeviceView?.ChainId;
        return [.. project.Chains
            .Where(c => (c.Owner.Kind == ChainOwnerKind.Track && tracks.Contains(c.Owner.Track)) || c.Id == shown)
            .SelectMany(c => c.Devices)
            .Select(d => d.Id)];
    }

    // The latest wanted visibility wins; one request at a time per device.
    private void Want(DeviceId device, EditorState state, bool visible)
    {
        state.Wanted = visible;
        if (state.Busy || state.Opening || state.Applied == visible)
        {
            return;
        }

        state.Busy = true;
        _ = ApplyAsync(device, state, state.RequestGeneration);
    }

    private async Task ApplyAsync(DeviceId device, EditorState state, int workGeneration)
    {
        try
        {
            while (workGeneration == state.RequestGeneration && state.Applied != state.Wanted && IsOpen(device) && !state.Opening)
            {
                var visible = state.Wanted;
                var generation = _host.EditorGenerationOf(device);
                var applied = await _host.SetEditorVisibleAsync(device, visible);
                if (workGeneration != state.RequestGeneration || generation != _host.EditorGenerationOf(device) || state.Opening)
                {
                    continue;
                }

                if (applied)
                {
                    state.Applied = visible;
                }
                else if (!visible)
                {
                    // A plugin-owned window that will not hide stays open, and is not reported hidden.
                    state.CannotHide = true;
                    state.Wanted = state.Applied;
                    _owner.AddMessage(MessageSeverity.Info, "Plugins", "This plugin manages its editor's window itself and cannot hide it, so it stays open when another track is selected.");
                }
                else
                {
                    state.Wanted = state.Applied;
                }
            }
        }
        finally
        {
            if (workGeneration == state.RequestGeneration)
            {
                state.Busy = false;
            }

            _owner.RefreshDevicePanels();
        }
    }

    // The latest wanted header wins; one request at a time per device.
    private void WantHeader(DeviceId device, EditorState state, PluginEditorHeader header)
    {
        state.HeaderWanted = header;
        if (state.NoHeader || state.HeaderBusy || state.Opening || state.HeaderShown == header)
        {
            return;
        }

        state.HeaderBusy = true;
        _ = ApplyHeaderAsync(device, state, state.RequestGeneration);
    }

    private async Task ApplyHeaderAsync(DeviceId device, EditorState state, int workGeneration)
    {
        try
        {
            while (workGeneration == state.RequestGeneration && state.HeaderShown != state.HeaderWanted && !state.NoHeader && !state.Opening && IsOpen(device))
            {
                var header = state.HeaderWanted;
                var generation = state.HeaderGeneration;
                var applied = await _host.SetEditorHeaderAsync(device, header);
                if (workGeneration != state.RequestGeneration)
                {
                    break;
                }

                if (applied)
                {
                    // Forgotten meanwhile (a click flipped a button), so what the window shows is unknown again.
                    state.HeaderShown = generation == state.HeaderGeneration ? header : null;
                }
                else if (generation == state.HeaderGeneration)
                {
                    // A window the plugin owns has no header; it is not asked again until the editor is reopened. A
                    // failure for a window that has since closed or been reopened says nothing about the new one.
                    state.NoHeader = true;
                }
            }
        }
        finally
        {
            if (workGeneration == state.RequestGeneration)
            {
                state.HeaderBusy = false;
            }
        }
    }

    // A window optimistically flips its button, so send back what Bluestone settles on. Bypass and pin clicks retain
    // their previous close behavior; keyboard clicks are guarded before reaching here and toggle the shared state.
    private void OnButton(DeviceId device, PluginEditorButton button, bool on)
    {
        if (_owner.Project.FindDevice(device) is null)
        {
            return;
        }

        ForgetHeader(State(device));
        switch (button)
        {
            case PluginEditorButton.Bypass:
                _owner.Execute(DeviceCommands.SetBypassed(device, on, _owner.Devices.Lookup));
                break;
            case PluginEditorButton.Pin when FollowsSelection:
                SetPinned(device, on);
                break;
        }

        SyncHeaders();
    }

    // What the window shows is no longer known; the next sync sends the header even if it looks unchanged.
    private static void ForgetHeader(EditorState state)
    {
        state.HeaderShown = null;
        state.HeaderGeneration++;
    }

    private void OnKey(DeviceId device, PluginEditorKey key, uint timestamp)
    {
        if (!_states.TryGetValue(device, out var state) || state.Opening || _owner.Keyboard?.IsEnabled != true
            || state.KeysUnsupported || !(state.KeyboardBusy || state.KeyboardApplied == true) || !IsOpen(device))
        {
            return;
        }

        if (key.Down)
        {
            // Once a hide is wanted, held keys were released and no release may follow, so nothing new is held.
            if (!state.Wanted || (state.Held.ContainsKey(key.Usage) && !key.Repeat))
            {
                return;
            }

            state.Held.TryAdd(key.Usage, timestamp);
        }
        else if (!state.Held.TryGetValue(key.Usage, out var pressedAt)
            || unchecked((int)(timestamp - pressedAt)) < 0
            || !state.Held.Remove(key.Usage))
        {
            return;
        }

        KeyForwarded?.Invoke(this, key);
    }

    // A failed request and its retry must not replay keys queued for the earlier attempt.
    private void AdvanceKeyEpoch(DeviceId device) =>
        _keyEpochs.AddOrUpdate(device, 1, static (_, epoch) => unchecked(epoch + 1));

    private void OnStatusChanged(DeviceId device)
    {
        if (_states.TryGetValue(device, out var state) && !IsOpen(device))
        {
            // Closed, or its worker went away: release what it held; the next window starts shown, with an empty header.
            ReleaseHeld(state);
            state.KeyboardGeneration++;
            state.RequestGeneration++;
            state.KeyboardBusy = false;
            state.KeyboardWork = Task.CompletedTask;
            state.Busy = false;
            state.HeaderBusy = false;
            state.KeyboardApplied = null;
            state.KeyboardFailed = false;
            state.KeysUnsupported = false;
            state.Applied = true;
            state.Wanted = true;
            ForgetHeader(state);
            state.NoHeader = false;
        }
        else if (IsOpen(device))
        {
            // An editor that came back on its own (its worker restarted) is told its header.
            if (_states.TryGetValue(device, out state))
            {
                QueueKeyboard(device, state);
            }

            SyncHeaders();
        }
    }

    private void ReleaseHeld(EditorState state)
    {
        var held = state.Held.Keys.ToList();
        state.Held.Clear();
        foreach (var usage in held)
        {
            KeyForwarded?.Invoke(this, new PluginEditorKey(usage, 0, Down: false, Repeat: false));
        }
    }

    private EditorState State(DeviceId device)
    {
        if (!_states.TryGetValue(device, out var state))
        {
            state = new EditorState();
            _states[device] = state;
        }

        return state;
    }

    private sealed class EditorState
    {
        public bool Pinned { get; set; }

        public bool KeysUnsupported { get; set; }

        public bool CannotHide { get; set; }

        public bool Opening { get; set; }

        public int RequestGeneration { get; set; }

        public long OpeningGeneration { get; set; }

        public long InvalidatedGeneration { get; set; }

        public bool? KeyboardApplied { get; set; }

        public bool KeyboardBusy { get; set; }

        public bool KeyboardFailed { get; set; }

        public int KeyboardGeneration { get; set; }

        public Task KeyboardWork { get; set; } = Task.CompletedTask;

        /// <summary>The visibility the worker was last told (a new window is visible).</summary>
        public bool Applied { get; set; } = true;

        public bool Wanted { get; set; } = true;

        public bool Busy { get; set; }

        /// <summary>The header the window was last told (null: not yet, or no longer known).</summary>
        public PluginEditorHeader? HeaderShown { get; set; }

        public PluginEditorHeader HeaderWanted { get; set; }

        public bool HeaderBusy { get; set; }

        /// <summary>Counts <see cref="ForgetHeader"/> calls, so a request in flight does not record a header the window may not show.</summary>
        public int HeaderGeneration { get; set; }

        /// <summary>The window is the plugin's own and has no header.</summary>
        public bool NoHeader { get; set; }

        public Dictionary<int, uint> Held { get; } = [];
    }

    private readonly record struct PendingKeyboardInput(PluginEditorInputStamp Stamp, bool IsCaps, bool On);

}
