using System.Reflection;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Presentation;
using Bluestone.Profiles;
using Bluestone.Tests.Unit.Plugins;

namespace Bluestone.Tests.Unit.Presentation;

/// <summary>
/// Floating plugin editors: following the selected track, pinning, coalesced requests, keys sent to Bluestone, releases
/// so no forwarded key is left held, and the header on each window (Bypass, Pin, Keys) kept in step with the panel.
/// </summary>
public sealed class PluginEditorWindowsTests : IAsyncLifetime
{
    private readonly VirtualClock _clock = new(TimeSpan.FromSeconds(5));
    private readonly LoopbackMidiProvider _provider;
    private readonly EndpointDirectory _endpoints;
    private readonly ComputerKeyboardProvider _keyboardProvider;
    private readonly ComputerKeyboardViewModel _keyboard;
    private readonly ProjectSession _session = new();
    private readonly MainViewModel _vm;
    private readonly FakeEditorHost _host = new();
    private readonly PluginEditorWindows _windows;
    private readonly List<PluginEditorKey> _forwarded = [];

    public PluginEditorWindowsTests()
    {
        _provider = new LoopbackMidiProvider(_clock);
        _keyboardProvider = new ComputerKeyboardProvider(_clock);
        _keyboard = new ComputerKeyboardViewModel(_keyboardProvider);
        _endpoints = new EndpointDirectory([_provider]);
        var playback = new PlaybackController(_session, _endpoints, ProfileCatalog.Empty, _clock, startThread: false);
        _vm = new MainViewModel(_session, playback, _endpoints, new NoUi(), new ImmediateDispatcher(), keyboard: _keyboard);
        _windows = new PluginEditorWindows(_vm, _host, new ImmediateDispatcher(), keyRoutingSupported: true);
        _windows.KeyForwarded += (_, key) => _forwarded.Add(key);
    }

    public async ValueTask InitializeAsync()
    {
        await _vm.InitializeAsync();
        foreach (var name in new[] { "A", "B" })
        {
            var track = Track.Create(name, TrackRole.Hybrid);
            _session.Execute(ProjectCommands.AddTrack(track));
            _session.Execute(DeviceCommands.InsertDevice(track.Id, TestDevices.Instance(TestDevices.Synth), TestDevices.Lookup));
        }

        await Task.Yield();
    }

    public async ValueTask DisposeAsync()
    {
        await _vm.DisposeAsync();
        _endpoints.Dispose();
        _provider.Dispose();
        _keyboardProvider.Dispose();
    }

    private DeviceId DeviceOn(int track) => _session.Project.ChainOf(_session.Project.Sequence.Tracks[track].Id)!.Devices[0].Id;

    // MainViewModel notifies its own coordinator (created with a real plugin host); this one is told directly.
    private void Select(int track)
    {
        _vm.Select(_vm.Tracks[track]);
        _windows.SelectionChanged();
    }

    [Fact]
    public async Task AnUnpinnedEditor_HidesWhenItsTrackIsDeselected_AndReturnsWithIt_WhileAPinnedOneStays()
    {
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        Select(0);
        await _windows.OpenAsync(a);
        await _windows.OpenAsync(b);
        _windows.SetPinned(b, true);

        Select(1);
        Assert.False(_host.Visible[a]);
        Assert.True(_windows.IsHiddenByFollow(a));

        Select(0);
        Assert.True(_host.Visible[a]);
        Assert.True(_host.Visible[b]);
        Assert.True(_host.IsEditorOpen(a), "Hiding never closes the editor.");
    }

    [Fact]
    public async Task AnEditorThatCannotHide_StaysOpen_IsNotReportedHidden_AndLosesItsPin()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        _host.CanHide = false;

        Select(1);

        Assert.True(_host.Visible[a]);
        Assert.False(_windows.IsHiddenByFollow(a));
        Assert.False(_windows.CanHide(a));
        var requests = _host.VisibilityRequests;
        Select(0);
        Select(1);
        Assert.Equal(requests, _host.VisibilityRequests);
    }

    [Fact]
    public async Task WithFollowingOff_EditorsStayOpen_AndHiddenOnesComeBack()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        Select(1);
        Assert.False(_host.Visible[a]);

        _host.Follow = false;
        _host.RaiseHostingChanged();

        Assert.True(_host.Visible[a]);
        Select(0);
        Select(1);
        Assert.True(_host.Visible[a]);
    }

    [Fact]
    public async Task RapidSelectionChanges_SendOneRequestAtATime_AndEndAtTheLatest()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.Hold = hold;

        Select(1);
        Select(0);
        Select(1);
        Assert.Equal(1, _host.VisibilityRequests);

        hold.SetResult();
        await _host.Settled();
        Assert.False(_host.Visible[a]);
        Assert.True(_host.VisibilityRequests <= 2);
    }

    [Fact]
    public async Task KeysGoToBluestone_FromBothEditors_AndHeldOnesAreReleased_WhenSwitchedBackHiddenOrClosed()
    {
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        Select(0);
        await _windows.OpenAsync(a);
        await _windows.OpenAsync(b);
        Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));

        _host.Key(a, new PluginEditorKey(29, 0, Down: true, Repeat: false));
        _host.Key(b, new PluginEditorKey(27, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(29, 0, Down: true, Repeat: true));
        Assert.Equal([29, 27, 29], _forwarded.Select(k => k.Usage));

        await _windows.SetKeysToBluestoneAsync(a, false);
        Assert.Contains(new PluginEditorKey(29, 0, Down: false, Repeat: false), _forwarded);
        Assert.Contains(new PluginEditorKey(27, 0, Down: false, Repeat: false), _forwarded);

        await _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        Select(1);
        Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), _forwarded[^1]);

        Select(0);
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        _host.Close(a);
        Assert.Equal(new PluginEditorKey(5, 0, Down: false, Repeat: false), _forwarded[^1]);
        Assert.False(_keyboard.IsSounding);
    }

    [Fact]
    public async Task CloseStatus_ReleasesHeldNotesBeforeWorkerCloseCompletes()
    {
        using var input = await _keyboardProvider.OpenInputAsync(ComputerKeyboardProvider.InputId, TestContext.Current.CancellationToken);
        var received = new List<byte[]>();
        input.SetReceiver((message, _) => received.Add(message.ToArray()));
        _windows.KeyForwarded += (_, key) =>
        {
            if (key.Down)
            {
                _keyboard.Press(key.Usage - 4);
            }
            else
            {
                _keyboard.Release(key.Usage - 4);
            }
        };
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        Assert.True(_keyboard.IsSounding);
        var workerClose = new TaskCompletionSource();

        var closing = _host.CloseWhileWorkerPending(a, workerClose.Task);
        try
        {
            Assert.False(closing.IsCompleted);
            Assert.Equal(0, _host.EditorGenerationOf(a));
            Assert.False(_keyboard.IsSounding);
            Assert.Equal([[0x90, 60, 100], [0x80, 60, 0]], received);
            Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), _forwarded[^1]);
        }
        finally
        {
            workerClose.TrySetResult();
            await closing;
        }
    }

    [Fact]
    public async Task ReopenWhileReportedOpen_ReleasesHeldAndBuffersNewIncarnationInput()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false), 10);
        var oldGeneration = _host.EditorGenerationOf(a);
        var hold = new TaskCompletionSource();
        _host.OpenHold = hold;

        var reopening = _windows.OpenAsync(a);
        Assert.True(_host.IsEditorOpen(a));
        Assert.NotEqual(oldGeneration, _host.EditorGenerationOf(a));
        Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), _forwarded[^1]);
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false), 20, oldGeneration);
        _host.CapsLock(a, false, 21, oldGeneration);
        _host.Click(a, PluginEditorButton.Keys, false, 22);
        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(2, _forwarded.Count);
        hold.SetResult();

        Assert.Null(await reopening);
        Assert.False(_keyboard.IsEnabled);
        Assert.False(_host.KeysToHost[a]);
    }

    [Fact]
    public async Task OldInputAcceptedDuringReopenBeforeGenerationChanges_IsReplayed()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        var generation = host.EditorGenerationOf(a);
        host.BeforeGenerationChange = () => host.CapsLock(a, true, 10, generation);

        Assert.Null(await windows.OpenAsync(a));
        dispatcher.Drain();
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task ReopenWhileOldRoutingRequestStalls_AppliesRoutingToNewIncarnation()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        _keyboard.IsEnabled = false;
        _keyboard.IsEnabled = true;

        var reopening = _windows.OpenAsync(a);
        var completedBeforeOldRequest = reopening.IsCompleted;
        var routedBeforeOldRequest = _host.KeysToHost[a];
        hold.SetResult();
        Assert.Null(await reopening);
        await _host.Settled();

        Assert.True(completedBeforeOldRequest);
        Assert.True(routedBeforeOldRequest);
        Assert.True(_host.KeysToHost[a]);
    }

    [Fact]
    public async Task ReopenWhileOldHeaderRequestStalls_SendsHeaderToNewIncarnation()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.HeaderHold = hold;
        var style = new PluginEditorHeaderStyle(1, 2, 3, 4, 5);
        _windows.HeaderStyle = style;

        var reopening = _windows.OpenAsync(a);
        var styleBeforeOldRequest = _host.Headers[a].Style;
        hold.SetResult();
        Assert.Null(await reopening);
        await _host.Settled();

        Assert.Equal(style, styleBeforeOldRequest);
        Assert.Equal(style, _host.Headers[a].Style);
    }

    [Fact]
    public async Task ReopenWhileOldVisibilityRequestStalls_AppliesNewVisibility()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.Hold = hold;
        Select(1);

        Assert.Null(await _windows.OpenAsync(a));
        _windows.SelectionChanged();
        var hiddenBeforeOldRequest = !_host.Visible[a];
        hold.SetResult();
        await _host.Settled();

        Assert.True(hiddenBeforeOldRequest);
        Assert.False(_host.Visible[a]);
        Assert.True(_windows.CanHide(a));
    }

    [Fact]
    public async Task KeysArrivingWhileAHideIsInFlight_AreNotHeld()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        var hold = new TaskCompletionSource();
        _host.Hold = hold;

        Select(1);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: true));
        hold.SetResult();
        await _host.Settled();

        Assert.False(_host.Visible[a]);
        Assert.Empty(_forwarded);
    }

    [Fact]
    public async Task GlobalKeyboard_LastThroughReopening_AndSurvivesARefusedRoute()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        _host.Close(a);

        await _windows.OpenAsync(a);
        Assert.True(_host.KeysToHost[a]);

        _host.CanRoute = false;
        _host.Close(a);
        await _windows.OpenAsync(a);
        Assert.True(_windows.SendsKeysToBluestone(a));
        Assert.True(_keyboard.IsEnabled);
        Assert.False(_windows.CanRouteKeys(a));
        Assert.False(await _windows.SetKeysToBluestoneAsync(a, true));
        Assert.Equal(PluginEditorButtonState.On, _host.Headers[a].Keys);
    }

    private static PluginEditorButtonState Keys(bool on) =>
        on ? PluginEditorButtonState.On
        : PluginEditorButtonState.Off;

    private bool IsBypassed(DeviceId device) => _session.Project.FindDevice(device)!.Value.Device.IsBypassed;

    [Fact]
    public async Task AnOpenedEditor_IsToldItsHeader_AndTheHeaderFollowsThePanelAndTheProject()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        Assert.Equal(new PluginEditorHeader(PluginEditorButtonState.Off, PluginEditorButtonState.Off, Keys(false)), _host.Headers[a]);

        _windows.SetPinned(a, true);
        Assert.Equal(PluginEditorButtonState.On, _host.Headers[a].Pin);

        await _windows.SetKeysToBluestoneAsync(a, true);
        Assert.Equal(Keys(true), _host.Headers[a].Keys);

        // Bypassed from the device panel (or undone): MainViewModel tells its own coordinator; this one is told directly.
        _session.Execute(DeviceCommands.SetBypassed(a, true, TestDevices.Lookup));
        _windows.SyncHeaders();
        Assert.Equal(PluginEditorButtonState.On, _host.Headers[a].Bypass);

        // Not following the selection, a pin means nothing, so it is not shown.
        _host.Follow = false;
        _host.RaiseHostingChanged();
        Assert.Equal(PluginEditorButtonState.Hidden, _host.Headers[a].Pin);

        var requests = _host.HeaderRequests;
        _windows.SyncHeaders();
        Assert.Equal(requests, _host.HeaderRequests);
    }

    [Fact]
    public async Task HeaderStyleChange_ResendsOpenHeaderWithoutChangingButtons()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _windows.SetPinned(a, true);
        _host.Click(a, PluginEditorButton.Bypass, true);
        _host.Click(a, PluginEditorButton.Keys, true);
        var before = _host.Headers[a];
        Assert.Equal(new PluginEditorHeader(PluginEditorButtonState.On, PluginEditorButtonState.On, PluginEditorButtonState.On), before);
        var requests = _host.HeaderRequests;
        var style = new PluginEditorHeaderStyle(0x102030, 0x405060, 0x708090, 0xA0B0C0, 60);

        _windows.HeaderStyle = style;

        Assert.Equal(requests + 1, _host.HeaderRequests);
        Assert.Equal(before with { Style = style }, _host.Headers[a]);
        _windows.HeaderStyle = style;
        Assert.Equal(requests + 1, _host.HeaderRequests);
    }

    [Fact]
    public async Task HeaderClicks_ChangeWhatThePanelChanges_AndABypassIsUndoable()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);

        _host.Click(a, PluginEditorButton.Bypass, true);
        Assert.True(IsBypassed(a));
        Assert.Equal(PluginEditorButtonState.On, _host.Headers[a].Bypass);
        _session.History.Undo();
        Assert.False(IsBypassed(a));

        _host.Click(a, PluginEditorButton.Pin, true);
        Assert.True(_windows.IsPinned(a));
        Select(1);
        Assert.True(_host.Visible[a], "Pinned from its own window, it stays.");

        _host.Click(a, PluginEditorButton.Keys, true);
        await _host.Settled();
        Assert.True(_windows.SendsKeysToBluestone(a));
        Assert.Equal(Keys(true), _host.Headers[a].Keys);
    }

    [Fact]
    public async Task TwoHeadersAndCapsSnapshots_StayInSync_WithoutLosingButtonOverrides()
    {
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await _windows.OpenAsync(a);
        await _windows.OpenAsync(b);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _host.Click(a, PluginEditorButton.Keys, true, 20);

        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(Keys(true), _host.Headers[a].Keys);
        Assert.Equal(Keys(true), _host.Headers[b].Keys);
        Assert.True(_host.KeysToHost[a]);
        Assert.True(_host.KeysToHost[b]);

        _keyboard.ObserveCapsLock(false, 30, CapsLockObservationKind.Snapshot);
        Assert.True(_keyboard.IsEnabled);
        _keyboard.ObserveCapsLock(true, 40, CapsLockObservationKind.Event);
        _host.Click(b, PluginEditorButton.Keys, false, 50);
        _keyboard.ObserveCapsLock(true, 60, CapsLockObservationKind.Snapshot);
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(Keys(false), _host.Headers[a].Keys);
        Assert.Equal(Keys(false), _host.Headers[b].Keys);
        _keyboard.ObserveCapsLock(false, 70, CapsLockObservationKind.Event);
        _keyboard.ObserveCapsLock(true, 80, CapsLockObservationKind.Event);
        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(Keys(true), _host.Headers[a].Keys);
    }

    [Fact]
    public async Task RapidClicksFromTwoStaleHeaders_ToggleCurrentGlobalState()
    {
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await _windows.OpenAsync(a);
        await _windows.OpenAsync(b);
        var hold = new TaskCompletionSource();
        _host.HeaderHold = hold;

        _host.Click(a, PluginEditorButton.Keys, true);
        _host.Click(b, PluginEditorButton.Keys, true);
        Assert.False(_keyboard.IsEnabled);
        hold.SetResult();
        await _host.Settled();

        Assert.Equal(Keys(false), _host.Headers[a].Keys);
        Assert.Equal(Keys(false), _host.Headers[b].Keys);
        Assert.False(_host.KeysToHost[a]);
        Assert.False(_host.KeysToHost[b]);
    }

    [Fact]
    public async Task UnsupportedRouting_DoesNotDisableTheGlobalHeaderButton()
    {
        var host = new FakeEditorHost();
        var windows = new PluginEditorWindows(_vm, host, new ImmediateDispatcher(), keyRoutingSupported: false);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);

        host.Click(a, PluginEditorButton.Keys, true);
        Assert.True(_keyboard.IsEnabled);
        Assert.False(windows.CanRouteKeys(a));
        Assert.Equal(Keys(true), windows.HeaderOf(a, false).Keys);
        Assert.False(host.KeysToHost[a]);

        host.Click(a, PluginEditorButton.Keys, false);
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(Keys(false), windows.HeaderOf(a, false).Keys);
    }

    [Fact]
    public async Task CapsObservation_BypassesRouting_AndDuplicatesDoNotResetOverrides()
    {
        var host = new FakeEditorHost();
        var windows = new PluginEditorWindows(_vm, host, new ImmediateDispatcher(), keyRoutingSupported: false);
        var a = DeviceOn(0);
        var forwarded = new List<PluginEditorKey>();
        windows.KeyForwarded += (_, key) => forwarded.Add(key);
        await windows.OpenAsync(a);

        host.CapsLock(a, true);
        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(Keys(true), host.Headers[a].Keys);
        host.Click(a, PluginEditorButton.Keys, false);
        host.CapsLock(a, true);
        Assert.False(_keyboard.IsEnabled);
        host.CapsLock(a, false);
        host.CapsLock(a, true);
        Assert.True(_keyboard.IsEnabled);
        Assert.Empty(forwarded);
    }

    [Fact]
    public async Task CapsFromDifferentEditors_ReplaysPhysicalOrderInsteadOfArrivalOrder()
    {
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await _windows.OpenAsync(a);
        await _windows.OpenAsync(b);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);

        _host.CapsLock(b, false, 40);
        _host.CapsLock(a, true, 20);

        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
    }

    [Fact]
    public async Task LateCapsTransition_ReplaysAroundBothEditorOverrides()
    {
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await _windows.OpenAsync(a);
        await _windows.OpenAsync(b);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);

        _host.CapsLock(b, false, 40);
        _host.Click(a, PluginEditorButton.Keys, true, 30);
        _host.Click(b, PluginEditorButton.Keys, true, 50);
        _host.CapsLock(a, true, 20);

        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(Keys(true), _host.Headers[a].Keys);
        Assert.Equal(Keys(true), _host.Headers[b].Keys);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
    }

    [Fact]
    public async Task OpeningInput_IsAppliedOnlyAfterSuccessfulOpen()
    {
        var a = DeviceOn(0);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        var hold = new TaskCompletionSource();
        _host.OpenHold = hold;
        var opening = _windows.OpenAsync(a);
        Assert.False(_host.IsEditorOpen(a));
        Assert.True(_host.EditorGenerationOf(a) > 0);

        _host.CapsLock(a, true, 20);
        _host.Click(a, PluginEditorButton.Keys, false, 30);
        Assert.False(_keyboard.IsEnabled);
        hold.SetResult();

        Assert.Null(await opening);
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(Keys(false), _host.Headers[a].Keys);
        _host.CapsLock(a, false, 40);
        _host.CapsLock(a, true, 50);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task FailedOpenAndReopen_DiscardOldIncarnationInput()
    {
        var a = DeviceOn(0);
        var hold = new TaskCompletionSource();
        _host.OpenHold = hold;
        _host.OpenError = "failed";
        var opening = _windows.OpenAsync(a);
        var oldGeneration = _host.EditorGenerationOf(a);
        _host.CapsLock(a, true, 10);
        _host.Click(a, PluginEditorButton.Keys, true, 20);
        hold.SetResult();
        Assert.Equal("failed", await opening);
        Assert.False(_keyboard.IsEnabled);

        Assert.Null(await _windows.OpenAsync(a));
        Assert.NotEqual(oldGeneration, _host.EditorGenerationOf(a));
        _host.CapsLock(a, true, 30, oldGeneration);
        _host.Click(a, PluginEditorButton.Keys, true, 40, oldGeneration);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false), 50, oldGeneration);
        Assert.False(_keyboard.IsEnabled);
        Assert.Empty(_forwarded);
        _host.CapsLock(a, true, 60);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task CanceledOpen_DiscardsBufferedInputsBeforeReopen()
    {
        var a = DeviceOn(0);
        var hold = new TaskCompletionSource();
        _host.OpenHold = hold;
        var opening = _windows.OpenAsync(a);
        var generation = _host.EditorGenerationOf(a);
        _host.CapsLock(a, true, 10);
        hold.SetCanceled(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);

        Assert.Null(await _windows.OpenAsync(a));
        _host.Click(a, PluginEditorButton.Keys, true, 20, generation);
        Assert.False(_keyboard.IsEnabled);
        _host.Click(a, PluginEditorButton.Keys, true, 30);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task ReplacementDuringOpen_DoesNotApplyOldInputOrDiscardNewInput()
    {
        var a = DeviceOn(0);
        var oldHold = new TaskCompletionSource();
        _host.OpenHold = oldHold;
        var oldOpening = _windows.OpenAsync(a);
        _host.CapsLock(a, true, 10);
        _host.Close(a);
        var newHold = new TaskCompletionSource();
        _host.OpenHold = newHold;
        var newOpening = _windows.OpenAsync(a);
        _host.Click(a, PluginEditorButton.Keys, true, 20);
        oldHold.SetResult();
        Assert.NotNull(await oldOpening);
        Assert.False(_keyboard.IsEnabled);
        newHold.SetResult();
        Assert.Null(await newOpening);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task OpeningInputDispatchedAfterSuccessfulClose_IsStillApplied()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var hold = new TaskCompletionSource();
        host.OpenHold = hold;
        var opening = windows.OpenAsync(a);
        host.CapsLock(a, true, 10);
        hold.SetResult();
        Assert.Null(await opening);
        host.Close(a);

        dispatcher.DrainLast();
        dispatcher.Drain();
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task OpeningInputDispatchedAfterFailedOpen_IsDiscarded()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var hold = new TaskCompletionSource();
        host.OpenHold = hold;
        host.OpenError = "failed";
        var opening = windows.OpenAsync(a);
        host.CapsLock(a, true, 10);
        hold.SetResult();
        Assert.Equal("failed", await opening);
        dispatcher.Drain();

        Assert.False(_keyboard.IsEnabled);
        Assert.Null(await windows.OpenAsync(a));
        host.CapsLock(a, true, 20);
        dispatcher.Drain();
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task FailedReopen_RetiredGenerationCannotSendInputUntilAnotherOpen()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        var oldGeneration = _host.EditorGenerationOf(a);
        _host.OpenError = "failed";

        Assert.Equal("failed", await _windows.OpenAsync(a));
        Assert.Equal(0, _host.EditorGenerationOf(a));
        Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), _forwarded[^1]);
        _host.CapsLock(a, false, generation: oldGeneration);
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false), generation: oldGeneration);
        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(2, _forwarded.Count);

        Assert.Null(await _windows.OpenAsync(a));
        _host.CapsLock(a, false);
        Assert.False(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task OpeningInputOverflow_WarnsAndNextInputWorks()
    {
        var a = DeviceOn(0);
        var hold = new TaskCompletionSource();
        _host.OpenHold = hold;
        var opening = _windows.OpenAsync(a);
        for (uint time = 1; time <= ComputerKeyboardViewModel.TimestampedHistoryCapacity + 1; time++)
        {
            _host.Click(a, PluginEditorButton.Keys, true, time);
        }

        hold.SetResult();
        Assert.Null(await opening);
        Assert.False(_keyboard.IsEnabled);
        Assert.Contains(_vm.Messages, message => message.Severity == MessageSeverity.Warning
            && message.Text.Contains("overflowed while opening", StringComparison.Ordinal));
        _host.Click(a, PluginEditorButton.Keys, true, 300);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task SameTimestamp_FailureWarnsRestoresHeaderAndCanRecover()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _host.CapsLock(a, true, 10);
        _host.Headers[a] = _host.Headers[a] with { Keys = Keys(false) };

        _host.Click(a, PluginEditorButton.Keys, false, 10);

        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(Keys(true), _host.Headers[a].Keys);
        Assert.Contains(_vm.Messages, message => message.Severity == MessageSeverity.Warning
            && message.Text.Contains("AmbiguousTimestamp", StringComparison.Ordinal));
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
        _host.Click(a, PluginEditorButton.Keys, false, 11);
        Assert.False(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task CompactedHistory_StaleInputWarnsAndNextInputWorks()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        for (uint time = 1; time <= ComputerKeyboardViewModel.TimestampedHistoryCapacity; time++)
        {
            _host.Click(a, PluginEditorButton.Keys, true, time);
        }

        _host.Click(a, PluginEditorButton.Keys, true, 257);
        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
        _host.Click(a, PluginEditorButton.Keys, true, 0);
        Assert.True(_keyboard.IsEnabled);
        Assert.Contains(_vm.Messages, message => message.Severity == MessageSeverity.Warning
            && message.Text.Contains("StaleTimestamp", StringComparison.Ordinal));
        _host.Click(a, PluginEditorButton.Keys, true, 258);
        Assert.False(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task ClockWithoutDesktopFailureObserver_ReportsAndRecovers()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _keyboard.InputTimestampSource = () => 100;
        _host.CapsLock(a, true, 10);
        _host.Click(a, PluginEditorButton.Keys, false, 10);

        Assert.Contains(_vm.Messages, message => message.Severity == MessageSeverity.Warning
            && message.Text.Contains("AmbiguousTimestamp", StringComparison.Ordinal));
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
        _host.Click(a, PluginEditorButton.Keys, false, 101);
        Assert.False(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task DesktopFailureObserver_OnlyReportsOnce()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _keyboard.InputTimestampSource = () => 100;
        var failures = new List<KeyboardTimelineResult>();
        _keyboard.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ComputerKeyboardViewModel.TimelineStatus)
                && _keyboard.TimelineStatus != KeyboardTimelineResult.Applied)
            {
                failures.Add(_keyboard.TimelineStatus);
                _keyboard.ResetTimestampedHistory(100, _keyboard.ObservedCapsLock, _keyboard.IsEnabled);
            }
        };
        _host.CapsLock(a, true, 10);
        _host.Click(a, PluginEditorButton.Keys, false, 10);

        Assert.Equal([KeyboardTimelineResult.AmbiguousTimestamp], failures);
        Assert.DoesNotContain(_vm.Messages, message => message.Text.Contains("AmbiguousTimestamp", StringComparison.Ordinal));
        _host.Click(a, PluginEditorButton.Keys, false, 101);
        Assert.False(_keyboard.IsEnabled);
    }

    [Fact]
    public void KeyboardOrderingWarning_UsesBoundedWarningMessages()
    {
        for (var index = 0; index <= 500; index++)
        {
            _vm.ReportKeyboardOrderingWarning($"warning {index}");
        }

        Assert.Equal(500, _vm.Messages.Count);
        Assert.Equal("warning 1", _vm.Messages[0].Text);
        Assert.Equal("warning 500", _vm.Messages[^1].Text);
        Assert.Equal(MessageSeverity.Warning, _vm.Messages[^1].Severity);
        Assert.Equal("Computer keyboard", _vm.Messages[^1].Source);
    }

    [Fact]
    public async Task DevicePanelToggle_UsesClockedTimelineInsteadOfInvalidatingIt()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _keyboard.InputTimestampSource = () => 20;

        Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));
        _host.CapsLock(a, false, 30);

        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
    }

    [Fact]
    public async Task DevicePanelToggleWithoutDesktopObserver_ReportsFailureAndCanRetry()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        uint now = 10;
        _keyboard.InputTimestampSource = () => now;

        Assert.False(await _windows.SetKeysToBluestoneAsync(a, true));
        Assert.Contains(_vm.Messages, message => message.Text.Contains("AmbiguousTimestamp", StringComparison.Ordinal));
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
        now = 11;
        Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task ReplayOfHistoricalOff_ReleasesHeldNotesWithoutAnotherNoteOn()
    {
        using var input = await _keyboardProvider.OpenInputAsync(ComputerKeyboardProvider.InputId, TestContext.Current.CancellationToken);
        var received = new List<byte[]>();
        input.SetReceiver((message, _) => received.Add(message.ToArray()));
        _windows.KeyForwarded += (_, key) =>
        {
            if (key.Down)
            {
                _keyboard.Press(key.Usage - 4);
            }
            else
            {
                _keyboard.Release(key.Usage - 4);
            }
        };
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await _windows.OpenAsync(a);
        await _windows.OpenAsync(b);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _host.CapsLock(a, true, 20);
        _host.CapsLock(a, true, 40);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false), 50);

        _host.CapsLock(b, false, 30);

        Assert.True(_keyboard.IsEnabled);
        Assert.Equal([[0x90, 60, 100], [0x80, 60, 0]], received);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false), 60);
        Assert.Equal(3, received.Count);
        Assert.Equal([0x90, 60, 100], received[^1]);
    }

    [Fact]
    public async Task DesktopReplayOfHistoricalOff_ClearsEditorHeldKeys()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _windows.KeyForwarded += (_, key) =>
        {
            if (key.Down)
            {
                _keyboard.Press(key.Usage - 4);
            }
            else
            {
                _keyboard.Release(key.Usage - 4);
            }
        };
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _host.CapsLock(a, true, 20);
        _host.CapsLock(a, true, 40);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false), 50);

        _keyboard.ObserveCapsLock(false, 30, CapsLockObservationKind.Event);
        Assert.True(_keyboard.IsEnabled);
        Assert.False(_keyboard.IsSounding);
        Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), _forwarded[^1]);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false), 60);
        Assert.True(_keyboard.IsSounding);
    }

    [Fact]
    public async Task LateKeyBeforeOffOn_IsDropped_ButEarlierReleaseStillStopsHeldKey()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _host.Click(a, PluginEditorButton.Keys, true, 20);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false), 25);
        _host.Click(a, PluginEditorButton.Keys, false, 30);
        _host.Click(a, PluginEditorButton.Keys, true, 40);
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false), 27);
        _host.Key(a, new PluginEditorKey(6, 0, Down: true, Repeat: false), 50);
        _host.CapsLock(a, false, 60);
        _host.Key(a, new PluginEditorKey(6, 0, Down: false, Repeat: false), 55);

        Assert.Equal(
            [new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false),
             new PluginEditorKey(6, 0, true, false), new PluginEditorKey(6, 0, false, false)],
            _forwarded);
    }

    [Fact]
    public async Task QueuedPreCloseGlobalEvents_ReplayAfterReopen_ButOldKeysDoNotForward()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var forwarded = new List<PluginEditorKey>();
        windows.KeyForwarded += (_, key) => forwarded.Add(key);
        await windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(true);

        host.CapsLock(a, false);
        host.Click(a, PluginEditorButton.Keys, false);
        host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        host.Close(a);
        await windows.OpenAsync(a);
        dispatcher.Drain();

        Assert.True(_keyboard.IsEnabled);
        Assert.Empty(forwarded);
    }

    [Fact]
    public async Task QueuedKey_FromBeforeOffOn_IsNotForwardedAfterReenable()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var forwarded = new List<PluginEditorKey>();
        windows.KeyForwarded += (_, key) => forwarded.Add(key);
        await windows.OpenAsync(a);
        _keyboard.IsEnabled = true;
        host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        _keyboard.IsEnabled = false;
        _keyboard.IsEnabled = true;
        dispatcher.Drain();

        Assert.Empty(forwarded);
    }

    [Fact]
    public async Task QueuedPreCloseCapsAndButton_BothReplayAfterClose()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        host.CapsLock(a, true);
        host.Click(a, PluginEditorButton.Keys, true);
        host.Close(a);
        dispatcher.Drain();

        Assert.False(_keyboard.IsEnabled);
        Assert.True(_keyboard.ObservedCapsLock);
    }

    [Fact]
    public async Task GlobalInputAcceptedBeforeClose_IsReplayedAfterCloseStatus()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        var generation = host.EditorGenerationOf(a);
        host.CapsLock(a, true, 20);
        host.Close(a);

        dispatcher.DrainLast();
        dispatcher.Drain();
        Assert.True(_keyboard.IsEnabled);
        host.CapsLock(a, false, 30, generation);
        host.Click(a, PluginEditorButton.Keys, false, 40, generation);
        dispatcher.Drain();
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task InputValidatedBeforeClose_ButPublishedAfterClose_IsApplied()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        var publish = host.AcceptCapsLock(a, true, 10);
        host.Close(a);
        publish();
        dispatcher.Drain();

        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task InstanceValidationBeforeClose_PublishesAfterCloseWithoutHoldingStatusLock()
    {
        using var directory = new TestDirectory();
        await using var manager = new PluginHostManager(new PluginHostOptions { DataDirectory = directory.Path });
        var identity = new PluginIdentity("test", "test", "test", "Test", "Test", PluginKind.Instrument, "1");
        var instance = new PluginInstance(manager, new PluginInstanceRequest(identity, 48_000, 64, 0, 2), 1, TimeSpan.Zero, 4);
        await using var bridge = new PluginDeviceHost(manager, _session, [identity]);
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        var generation = host.EditorGenerationOf(a);
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(PluginInstance).GetField("_editorGeneration", fields)!.SetValue(instance, generation);
        typeof(PluginInstance).GetField("_editorOpenOutcome", fields)!.SetValue(instance, Task.FromResult(true));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var publications = 0;
        instance.EditorGlobalInputAccepted += (_, _) =>
        {
            Interlocked.Increment(ref publications);
            entered.TrySetResult();
            release.Wait();
        };
        var acceptedHandler = (EventHandler<AcceptedEditorInput>)typeof(PluginDeviceHost)
            .GetMethod("AcceptedInputHandler", fields)!.Invoke(bridge, [a])!;
        instance.EditorGlobalInputAccepted += acceptedHandler;
        bridge.EditorGlobalInputAccepted += (_, input) => host.PublishAccepted(input);
        var notification = new PluginNotification(instance.Id, NotificationKind.EditorCapsLock, 0, 1, 10, generation, 1);
        var cancellationToken = TestContext.Current.CancellationToken;
        var publishing = Task.Run(() => instance.OnNotification(notification), cancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            await Task.Run(() => instance.CloseEditorAsync(cancellationToken), cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            host.Close(a);
        }
        finally
        {
            release.Set();
            await publishing;
        }

        instance.OnNotification(notification);
        dispatcher.Drain();
        Assert.Equal(1, publications);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task HeaderValidatedBeforeClose_ButPublishedAfterClose_IsApplied()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        var publish = host.AcceptKeysClick(a, true, 10);
        host.Close(a);
        publish();
        dispatcher.Drain();
        Assert.True(_keyboard.IsEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ValidatedOpeningInput_PublishedAfterClose_UsesOpenOutcome(bool succeeds)
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var hold = new TaskCompletionSource();
        host.OpenHold = hold;
        host.OpenError = succeeds ? null : "failed";
        var opening = windows.OpenAsync(a);
        var publish = host.AcceptCapsLock(a, true, 10);
        hold.SetResult();
        Assert.Equal(succeeds ? null : "failed", await opening);
        host.Close(a);
        publish();
        dispatcher.Drain();

        Assert.Equal(succeeds, _keyboard.IsEnabled);
    }

    [Fact]
    public async Task OpeningInput_AcknowledgedAfterClose_IsStillApplied()
    {
        var host = new FakeEditorHost { AckRetiredOpen = true };
        var dispatcher = new ImmediateDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var hold = new TaskCompletionSource();
        host.OpenHold = hold;
        var opening = windows.OpenAsync(a);
        host.CapsLock(a, true, 10);
        host.Close(a);
        hold.SetResult();

        Assert.NotNull(await opening);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task HeaderClickAcceptedBeforeClose_IsAppliedAfterCloseStatus()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        host.Click(a, PluginEditorButton.Keys, true, 10);
        host.Close(a);

        dispatcher.DrainLast();
        dispatcher.Drain();
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task AcceptedOldCaps_ReplaysWithNewEditorInputAfterReopen()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        host.CapsLock(a, true, 20);
        host.Close(a);
        await windows.OpenAsync(a);
        host.CapsLock(a, false, 30);

        dispatcher.DrainLast();
        dispatcher.Drain();
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
    }

    [Fact]
    public async Task ReopenBeforeCloseStatusIsDispatched_ReleasesOldHeldKeys()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var forwarded = new List<PluginEditorKey>();
        windows.KeyForwarded += (_, key) => forwarded.Add(key);
        await windows.OpenAsync(a);
        _keyboard.IsEnabled = true;
        host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        dispatcher.Drain();
        host.Close(a);
        await windows.OpenAsync(a);

        Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), forwarded[^1]);
        dispatcher.Drain();
        Assert.Equal(2, forwarded.Count);
    }

    [Fact]
    public async Task QueuedCapsFromAnotherEditor_DoesNotOverrideANewerPhysicalTransition()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _keyboard.ToggleAt(20);
        host.CapsLock(a, false, 30);

        // The physical state changed, but already matched the button override.
        _keyboard.ObserveCapsLock(true, 40, CapsLockObservationKind.Event);
        dispatcher.Drain();

        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task QueuedHeaderClick_ReplaysBeforeANewerMainKeyboardToggle()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        host.Click(a, PluginEditorButton.Keys, true, 10);
        _keyboard.ToggleAt(20);
        dispatcher.Drain();

        Assert.False(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task FreshCapsFromReopenedEditor_IsAcceptedAfterDiscardingOldCaps()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(false);
        host.CapsLock(a, true);
        host.Close(a);
        await windows.OpenAsync(a);
        host.CapsLock(a, true);
        dispatcher.Drain();

        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task TwoQueuedCapsTransitions_ApplyInArrivalOrder()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await windows.OpenAsync(a);
        await windows.OpenAsync(b);
        _keyboard.ObserveCapsLock(false);
        host.CapsLock(a, true);
        host.CapsLock(b, false);
        dispatcher.Drain();

        Assert.False(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task CapsFromTwoEditors_ReplaysTimestampOrderEvenIfDispatcherReorders()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await windows.OpenAsync(a);
        await windows.OpenAsync(b);
        _keyboard.ObserveCapsLock(false);
        host.CapsLock(a, true);
        host.CapsLock(b, false);

        dispatcher.DrainLast();
        dispatcher.Drain();

        Assert.False(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task NewerDuplicateCaps_DoesNotEraseEarlierQueuedButtonClick()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        _keyboard.ObserveCapsLock(false);
        host.Click(a, PluginEditorButton.Keys, true);
        host.CapsLock(a, false);

        dispatcher.DrainLast();
        dispatcher.Drain();

        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public async Task QueuedOldKey_AfterOffOn_DoesNotSendAnotherMidiNote()
    {
        using var input = await _keyboardProvider.OpenInputAsync(ComputerKeyboardProvider.InputId, TestContext.Current.CancellationToken);
        var received = new List<byte[]>();
        input.SetReceiver((message, _) => received.Add(message.ToArray()));
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var a = DeviceOn(0);
        windows.KeyForwarded += (_, key) =>
        {
            if (key.Down)
            {
                _keyboard.Press(key.Usage - 4);
            }
            else
            {
                _keyboard.Release(key.Usage - 4);
            }
        };
        await windows.OpenAsync(a);
        _keyboard.IsEnabled = true;
        host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        dispatcher.Drain();
        host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        _keyboard.IsEnabled = false;
        dispatcher.Drain();
        Assert.Equal([[0x90, 60, 100], [0x80, 60, 0]], received);
        host.Key(a, new PluginEditorKey(6, 0, Down: true, Repeat: false));
        _keyboard.IsEnabled = true;
        dispatcher.Drain();

        Assert.Equal([[0x90, 60, 100], [0x80, 60, 0]], received);
    }

    [Fact]
    public async Task EnablePending_RoutesCompleteAndHeldNotesBeforeAcknowledgement()
    {
        using var input = await _keyboardProvider.OpenInputAsync(ComputerKeyboardProvider.InputId, TestContext.Current.CancellationToken);
        var received = new List<byte[]>();
        input.SetReceiver((message, _) => received.Add(message.ToArray()));
        _windows.KeyForwarded += (_, key) =>
        {
            if (key.Down)
            {
                _keyboard.Press(key.Usage - 4);
            }
            else
            {
                _keyboard.Release(key.Usage - 4);
            }
        };
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        var enabling = _windows.SetKeysToBluestoneAsync(a, true);

        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(4, 0, Down: false, Repeat: false));
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        var beforeAcknowledgement = received.ToArray();
        hold.SetResult();
        Assert.True(await enabling);
        _host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));

        Assert.Equal<byte[]>([[0x90, 60, 100], [0x80, 60, 0], [0x90, 61, 100]], beforeAcknowledgement);
        Assert.Equal<byte[]>([[0x90, 60, 100], [0x80, 60, 0], [0x90, 61, 100], [0x80, 61, 0]], received);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnablePending_FailedOrCanceled_ReleasesHeldKeysAndRecovers(bool canceled)
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        var enabling = _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));

        if (canceled)
        {
            hold.SetCanceled(TestContext.Current.CancellationToken);
        }
        else
        {
            _host.FailAfterApply.Add(a);
            hold.SetResult();
        }

        Assert.False(await enabling);
        Assert.Equal([new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false)], _forwarded);
        _host.Key(a, new PluginEditorKey(4, 0, Down: false, Repeat: false));
        Assert.Equal(2, _forwarded.Count);

        if (!canceled)
        {
            _host.Close(a);
            Assert.Null(await _windows.OpenAsync(a));
        }
        else
        {
            Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));
        }

        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));
        Assert.Equal([new PluginEditorKey(5, 0, true, false), new PluginEditorKey(5, 0, false, false)], _forwarded.Skip(2));
    }

    [Fact]
    public async Task FailedEnable_QueuedOldKeyIsNotReplayedAfterRetry()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var forwarded = new List<PluginEditorKey>();
        windows.KeyForwarded += (_, key) => forwarded.Add(key);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        host.KeyboardHold = hold;
        var enabling = windows.SetKeysToBluestoneAsync(a, true);
        host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        hold.SetCanceled(TestContext.Current.CancellationToken);
        Assert.False(await enabling);
        Assert.True(await windows.SetKeysToBluestoneAsync(a, true));

        host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));
        dispatcher.Drain();
        Assert.Equal([new PluginEditorKey(5, 0, true, false), new PluginEditorKey(5, 0, false, false)], forwarded);
    }

    [Fact]
    public async Task EnablePending_UnexpectedExceptionReleasesHeldKeys()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        var enabling = _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        hold.SetException(new InvalidOperationException("request failed"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => enabling);
        Assert.Equal([new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false)], _forwarded);
        Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));
        Assert.Equal([new PluginEditorKey(5, 0, true, false), new PluginEditorKey(5, 0, false, false)], _forwarded.Skip(2));
    }

    [Fact]
    public async Task SuccessfulEnable_QueuedKeysStillForwardAfterAcknowledgement()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var forwarded = new List<PluginEditorKey>();
        windows.KeyForwarded += (_, key) => forwarded.Add(key);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        host.KeyboardHold = hold;
        var enabling = windows.SetKeysToBluestoneAsync(a, true);
        host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        host.Key(a, new PluginEditorKey(4, 0, Down: false, Repeat: false));
        hold.SetResult();
        Assert.True(await enabling);
        dispatcher.Drain();

        Assert.Equal([new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false)], forwarded);
    }

    [Fact]
    public async Task FailedEnable_DoesNotDiscardAnotherEditorsQueuedRelease()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var forwarded = new List<PluginEditorKey>();
        windows.KeyForwarded += (_, key) => forwarded.Add(key);
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await windows.OpenAsync(a);
        await windows.OpenAsync(b);
        var hold = new TaskCompletionSource();
        host.KeyboardHold = hold;
        var enabling = windows.SetKeysToBluestoneAsync(a, true);
        host.Key(b, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        dispatcher.Drain();
        host.Key(b, new PluginEditorKey(4, 0, Down: false, Repeat: false));
        hold.SetCanceled(TestContext.Current.CancellationToken);
        Assert.False(await enabling);
        dispatcher.Drain();

        Assert.Equal([new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false)], forwarded);
    }

    [Fact]
    public async Task EnablePending_DisableReleasesHeldAndRejectsKeysUntilReenabled()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        var enabling = _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));

        _keyboard.IsEnabled = false;
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        hold.SetResult();
        await enabling;
        Assert.Equal([new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false)], _forwarded);
        Assert.False(_host.KeysToHost[a]);

        Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));
        Assert.Equal([new PluginEditorKey(5, 0, true, false), new PluginEditorKey(5, 0, false, false)], _forwarded.Skip(2));
    }

    [Fact]
    public async Task EnablePending_CloseReopenAndOldCancellation_DoNotReleaseNewWindowKeys()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var oldGeneration = _host.EditorGenerationOf(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        var oldEnable = _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        _host.Close(a);
        Assert.Null(await _windows.OpenAsync(a));
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        hold.SetCanceled(TestContext.Current.CancellationToken);
        await oldEnable;
        _host.Key(a, new PluginEditorKey(6, 0, Down: true, Repeat: false), generation: oldGeneration);
        _host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));

        Assert.Equal(
            [new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false),
             new PluginEditorKey(5, 0, true, false), new PluginEditorKey(5, 0, false, false)],
            _forwarded);
    }

    [Fact]
    public async Task EnablePending_HideReleasesHeldAndRejectsNewKeys()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        var enabling = _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        Select(1);
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        hold.SetResult();
        Assert.True(await enabling);

        Assert.Equal([new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false)], _forwarded);
    }

    [Fact]
    public async Task KeyboardChangesDuringPendingRoute_CoalesceAndReleaseHeldKeys()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;

        _keyboard.IsEnabled = false;
        Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), _forwarded[^1]);
        _keyboard.IsEnabled = true;
        _keyboard.IsEnabled = false;
        Assert.Equal(3, _host.KeyboardRequests[a]);
        hold.SetResult();
        await _host.Settled();

        Assert.False(_host.KeysToHost[a]);
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(Keys(false), _host.Headers[a].Keys);
    }

    [Fact]
    public async Task ReopeningWhileOldKeyboardRequestIsPending_AppliesLatestStateToNewWindow()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        _keyboard.IsEnabled = true;

        _host.Close(a);
        var reopening = _windows.OpenAsync(a);
        _keyboard.IsEnabled = false;
        hold.SetResult();
        await reopening;

        Assert.False(_host.KeysToHost[a]);
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(Keys(false), _host.Headers[a].Keys);
    }

    [Fact]
    public async Task CanceledOldKeyboardRequest_DoesNotPreventReopenedEditorFromRouting()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        _keyboard.IsEnabled = true;

        _host.Close(a);
        var reopening = _windows.OpenAsync(a);
        hold.SetCanceled(TestContext.Current.CancellationToken);
        await reopening;

        Assert.True(_keyboard.IsEnabled);
        Assert.True(_host.KeysToHost[a]);
        Assert.Equal(Keys(true), _host.Headers[a].Keys);
        Assert.DoesNotContain(_vm.Messages, message => message.Text.Contains("cancelled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CanceledDisable_WarnsAndReleasesHeldKeys_ThenRetryReturnsKeys()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;

        var disabling = _windows.SetKeysToBluestoneAsync(a, false);
        hold.SetCanceled(TestContext.Current.CancellationToken);
        Assert.False(await disabling);
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), _forwarded[^1]);
        Assert.Contains(_vm.Messages, message => message.Severity == MessageSeverity.Warning
            && message.Text.Contains("cancelled", StringComparison.Ordinal)
            && message.Text.Contains("return", StringComparison.Ordinal));

        Assert.True(await _windows.SetKeysToBluestoneAsync(a, false));
        Assert.False(_host.KeysToHost[a]);
    }

    [Fact]
    public async Task CanceledEnable_WarnsAndCanBeRetried()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        var enabling = _windows.SetKeysToBluestoneAsync(a, true);
        hold.SetCanceled(TestContext.Current.CancellationToken);

        Assert.False(await enabling);
        Assert.True(_keyboard.IsEnabled);
        Assert.Contains(_vm.Messages, message => message.Severity == MessageSeverity.Warning
            && message.Text.Contains("cancelled", StringComparison.Ordinal));
        Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));
        Assert.True(_host.KeysToHost[a]);
    }

    [Fact]
    public async Task OneRefusedEditor_DoesNotChangeAnotherEditorOrGlobalState()
    {
        var a = DeviceOn(0);
        var b = DeviceOn(1);
        await _windows.OpenAsync(a);
        await _windows.OpenAsync(b);
        _host.Unroutable.Add(a);

        _host.Click(a, PluginEditorButton.Keys, true);

        Assert.True(_keyboard.IsEnabled);
        Assert.False(_windows.CanRouteKeys(a));
        Assert.True(_windows.CanRouteKeys(b));
        Assert.True(_host.KeysToHost[b]);
        Assert.Equal(Keys(true), _host.Headers[a].Keys);
        Assert.Equal(Keys(true), _host.Headers[b].Keys);
    }

    [Fact]
    public async Task FailedEnable_ExplicitlyReturnsKeysEvenIfTheWorkerAppliedIt()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        _host.FailAfterApply.Add(a);

        Assert.False(await _windows.SetKeysToBluestoneAsync(a, true));

        Assert.True(_keyboard.IsEnabled);
        Assert.False(_windows.CanRouteKeys(a));
        Assert.False(_host.KeysToHost[a]);
        Assert.Equal(3, _host.KeyboardRequests[a]);
    }

    [Fact]
    public async Task PendingDisable_OffOnRoutesNotesAndReleasesHeldAtSettlement()
    {
        using var input = await _keyboardProvider.OpenInputAsync(ComputerKeyboardProvider.InputId, TestContext.Current.CancellationToken);
        var received = new List<byte[]>();
        input.SetReceiver((message, _) => received.Add(message.ToArray()));
        _windows.KeyForwarded += (_, key) =>
        {
            if (key.Down)
            {
                _keyboard.Press(key.Usage - 4);
            }
            else
            {
                _keyboard.Release(key.Usage - 4);
            }
        };
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        var disabling = _windows.SetKeysToBluestoneAsync(a, false);
        var reenabling = _windows.SetKeysToBluestoneAsync(a, true);

        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(4, 0, Down: false, Repeat: false));
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        var beforeAcknowledgement = received.ToArray();
        hold.SetResult();
        await disabling;
        Assert.True(await reenabling);
        _host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));
        _host.Key(a, new PluginEditorKey(6, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(6, 0, Down: false, Repeat: false));

        Assert.Equal<byte[]>([[0x90, 60, 100], [0x80, 60, 0], [0x90, 61, 100]], beforeAcknowledgement);
        Assert.Equal<byte[]>(
            [[0x90, 60, 100], [0x80, 60, 0], [0x90, 61, 100], [0x80, 61, 0], [0x90, 62, 100], [0x80, 62, 0]],
            received);
        Assert.True(_host.KeysToHost[a]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PendingDisable_OffOnFailureReleasesHeldAndRoutingRecovers(int failure)
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        _keyboard.IsEnabled = false;
        var reenabling = _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));

        if (failure == 0)
        {
            _host.CanReturnKeys = false;
            hold.SetResult();
        }
        else if (failure == 1)
        {
            hold.SetCanceled(TestContext.Current.CancellationToken);
        }
        else
        {
            hold.SetException(new InvalidOperationException("request failed"));
        }

        if (failure == 2)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => reenabling);
            Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));
        }
        else
        {
            Assert.True(await reenabling);
        }

        _host.Key(a, new PluginEditorKey(4, 0, Down: false, Repeat: false));
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        _host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));
        Assert.Equal(
            [new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false),
             new PluginEditorKey(5, 0, true, false), new PluginEditorKey(5, 0, false, false)],
            _forwarded);
    }

    [Fact]
    public async Task PendingDisable_QueuedKeysDoNotCrossDisableSettlement()
    {
        var host = new FakeEditorHost();
        var dispatcher = new QueuedDispatcher();
        var windows = new PluginEditorWindows(_vm, host, dispatcher, keyRoutingSupported: true);
        var forwarded = new List<PluginEditorKey>();
        windows.KeyForwarded += (_, key) => forwarded.Add(key);
        var a = DeviceOn(0);
        await windows.OpenAsync(a);
        await windows.SetKeysToBluestoneAsync(a, true);
        var hold = new TaskCompletionSource();
        host.KeyboardHold = hold;
        _keyboard.IsEnabled = false;
        var reenabling = windows.SetKeysToBluestoneAsync(a, true);
        host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        dispatcher.Drain();
        host.Key(a, new PluginEditorKey(4, 0, Down: false, Repeat: false));
        host.Key(a, new PluginEditorKey(6, 0, Down: true, Repeat: false));
        hold.SetResult();
        Assert.True(await reenabling);
        host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));
        dispatcher.Drain();

        Assert.Equal(
            [new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false),
             new PluginEditorKey(5, 0, true, false), new PluginEditorKey(5, 0, false, false)],
            forwarded);
    }

    [Fact]
    public async Task PendingDisable_CloseReopenAndOldCancellationDoNotReleaseNewKeys()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        _keyboard.IsEnabled = false;
        var reenabling = _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        _host.Close(a);
        Assert.Null(await _windows.OpenAsync(a));
        _host.Key(a, new PluginEditorKey(5, 0, Down: true, Repeat: false));
        hold.SetCanceled(TestContext.Current.CancellationToken);
        await reenabling;
        _host.Key(a, new PluginEditorKey(5, 0, Down: false, Repeat: false));

        Assert.Equal(
            [new PluginEditorKey(4, 0, true, false), new PluginEditorKey(4, 0, false, false),
             new PluginEditorKey(5, 0, true, false), new PluginEditorKey(5, 0, false, false)],
            _forwarded);
    }

    [Fact]
    public async Task FailedDisable_ReleasesHeldNotes_AndCanRecoverOnNextToggle()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        await _windows.SetKeysToBluestoneAsync(a, true);
        _host.Key(a, new PluginEditorKey(4, 0, Down: true, Repeat: false));
        _host.CanReturnKeys = false;

        Assert.False(await _windows.SetKeysToBluestoneAsync(a, false));
        Assert.Equal(new PluginEditorKey(4, 0, Down: false, Repeat: false), _forwarded[^1]);
        Assert.False(_keyboard.IsEnabled);

        _host.CanReturnKeys = true;
        Assert.True(await _windows.SetKeysToBluestoneAsync(a, true));
        Assert.True(await _windows.SetKeysToBluestoneAsync(a, false));
        Assert.False(_host.KeysToHost[a]);
    }

    [Fact]
    public async Task FailedStaleEnable_StillAppliesTheLatestDisabledState()
    {
        var a = DeviceOn(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.KeyboardHold = hold;
        _keyboard.IsEnabled = true;
        _keyboard.IsEnabled = false;
        _host.Unroutable.Add(a);
        hold.SetResult();
        await _host.Settled();

        Assert.False(_keyboard.IsEnabled);
        Assert.False(_host.KeysToHost[a]);
        Assert.Equal(3, _host.KeyboardRequests[a]);
        Assert.True(_windows.CanRouteKeys(a));
    }

    [Fact]
    public void UnsupportedEditorPanel_StillOffersTheGlobalToggle()
    {
        var view = new DeviceViewViewModel(_vm, "test");
        var panel = new DevicePanelViewModel(view);
        var device = _session.Project.FindDevice(DeviceOn(0))!.Value.Device;
        var status = new DeviceStatus("Running")
        {
            Editor = new EditorWindowStatus(false, true, false, true) { CanRouteKeys = false },
        };

        panel.Sync(_session.Project, device, 0, 1, TestDevices.Synth, status, false);

        Assert.True(panel.EditorKeysToBluestone);
        Assert.True(panel.CanRouteEditorKeys);
        Assert.False(panel.EditorKeyRoutingSupported);
        Assert.Contains("cannot forward", panel.KeysTip);
    }

    [Fact]
    public async Task AClickHandledAfterItsWindowClosed_IsStillApplied()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);

        // The click and then the close arrive from the worker; the close is seen first.
        _host.Close(a);
        _host.Click(a, PluginEditorButton.Bypass, true);
        _host.Click(a, PluginEditorButton.Pin, true);

        Assert.True(IsBypassed(a));
        Assert.True(_windows.IsPinned(a));
    }

    [Fact]
    public async Task ARefusedClick_IsUndoneInTheWindow()
    {
        var a = DeviceOn(0);
        Select(0);
        _host.Follow = false;
        await _windows.OpenAsync(a);
        var requests = _host.HeaderRequests;

        // The window flipped a pin it should not have offered; Bluestone sends back what it shows.
        _host.Click(a, PluginEditorButton.Pin, true);

        Assert.False(_windows.IsPinned(a));
        Assert.Equal(requests + 1, _host.HeaderRequests);
        Assert.Equal(PluginEditorButtonState.Hidden, _host.Headers[a].Pin);
    }

    [Fact]
    public async Task AClickWhileAHeaderIsOnItsWay_IsStillUndoneInTheWindow()
    {
        var a = DeviceOn(0);
        Select(0);
        _host.Follow = false;
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.HeaderHold = hold;
        _session.Execute(DeviceCommands.SetBypassed(a, true, TestDevices.Lookup));
        _windows.SyncHeaders();
        var requests = _host.HeaderRequests;

        // Refused (no pin while editors do not follow), while the bypass's header is still on its way.
        _host.Click(a, PluginEditorButton.Pin, true);
        hold.SetResult();
        await _host.Settled();

        Assert.Equal(requests + 1, _host.HeaderRequests);
        Assert.Equal(new PluginEditorHeader(PluginEditorButtonState.On, PluginEditorButtonState.Hidden, Keys(false)), _host.Headers[a]);
    }

    [Fact]
    public async Task AHeaderThatFailsForAClosedWindow_DoesNotKeepTheReopenedOneWithoutItsHeader()
    {
        var a = DeviceOn(0);
        Select(0);
        await _windows.OpenAsync(a);
        var hold = new TaskCompletionSource();
        _host.HeaderHold = hold;
        _windows.SetPinned(a, true);

        // The window goes (its worker with it) and a new one opens while the old window's header is still on its way.
        _host.Close(a);
        await _windows.OpenAsync(a);
        hold.SetResult();
        await _host.Settled();

        Assert.Equal(PluginEditorButtonState.On, _host.Headers[a].Pin);
    }

    [Fact]
    public async Task AWindowWithoutAHeader_IsNotAskedAgain_UntilTheEditorIsReopened()
    {
        var a = DeviceOn(0);
        Select(0);
        _host.HasHeader = false;
        await _windows.OpenAsync(a);
        Assert.Equal(1, _host.HeaderRequests);

        _windows.SetPinned(a, true);
        _session.Execute(DeviceCommands.SetBypassed(a, true, TestDevices.Lookup));
        _windows.SyncHeaders();
        Assert.Equal(1, _host.HeaderRequests);

        _host.HasHeader = true;
        _host.Close(a);
        await _windows.OpenAsync(a);
        Assert.Equal(new PluginEditorHeader(PluginEditorButtonState.On, PluginEditorButtonState.On, Keys(false)), _host.Headers[a]);
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;

        public void Post(Action action) => action();
    }

    private sealed class QueuedDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _actions = [];

        public bool CheckAccess() => true;

        public void Post(Action action) => _actions.Enqueue(action);

        public void Drain()
        {
            while (_actions.TryDequeue(out var action))
            {
                action();
            }
        }

        public void DrainLast()
        {
            var actions = _actions.ToArray();
            _actions.Clear();
            for (var i = 0; i < actions.Length - 1; i++)
            {
                _actions.Enqueue(actions[i]);
            }

            actions[^1]();
        }
    }

    private sealed class NoUi : IUserInteraction
    {
        public Task<string?> PickOpenFileAsync(string title, IReadOnlyList<FileFilter> filters) => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName, FileFilter filter) => Task.FromResult<string?>(null);

        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool destructive) => Task.FromResult(true);

        public Task<UnsavedChangesChoice> AskToSaveChangesAsync(string projectName) => Task.FromResult(UnsavedChangesChoice.Discard);
    }

    private sealed class FakeEditorHost : IPluginEditorHost
    {
        private readonly HashSet<DeviceId> _open = [];
        private readonly Dictionary<DeviceId, int> _windows = [];
        private readonly Dictionary<DeviceId, long> _generations = [];
        private readonly Dictionary<long, TaskCompletionSource<bool>> _openOutcomes = [];
        private long _nextGeneration;
        private uint _time;
        private long _sequence;
        private Task _pending = Task.CompletedTask;

        public Dictionary<DeviceId, bool> Visible { get; } = [];

        public Dictionary<DeviceId, bool> KeysToHost { get; } = [];

        public bool Follow { get; set; } = true;

        public bool CanRoute { get; set; } = true;

        public bool CanReturnKeys { get; set; } = true;

        public HashSet<DeviceId> Unroutable { get; } = [];

        public HashSet<DeviceId> FailAfterApply { get; } = [];

        public int VisibilityRequests { get; private set; }

        public TaskCompletionSource? Hold { get; set; }

        public TaskCompletionSource? OpenHold { get; set; }

        public string? OpenError { get; set; }

        public bool AckRetiredOpen { get; set; }

        public Action? BeforeGenerationChange { get; set; }

        public TaskCompletionSource? KeyboardHold { get; set; }

        public Dictionary<DeviceId, int> KeyboardRequests { get; } = [];

        public bool EditorsFollowSelection => Follow;

        public event EventHandler<(DeviceId Device, PluginEditorKey Key, PluginEditorInputStamp Stamp)>? EditorKeyPressed;

        public event EventHandler<AcceptedPluginEditorInput>? EditorGlobalInputAccepted;

        public event EventHandler<(DeviceId Device, PluginEditorButton Button, bool On, PluginEditorInputStamp Stamp)>? EditorButtonClicked;

        public event EventHandler<DeviceId>? StatusChanged;

        public Dictionary<DeviceId, PluginEditorHeader> Headers { get; } = [];

        public int HeaderRequests { get; private set; }

        /// <summary>False for a window the plugin owns, which has no header.</summary>
        public bool HasHeader { get; set; } = true;

        public TaskCompletionSource? HeaderHold { get; set; }

        public async Task<bool> SetEditorHeaderAsync(DeviceId device, PluginEditorHeader header, CancellationToken cancellationToken = default)
        {
            HeaderRequests++;
            var window = _open.Contains(device) ? _windows[device] : 0;
            var generation = EditorGenerationOf(device);
            var hold = HeaderHold;
            HeaderHold = null;
            if (hold is not null)
            {
                _pending = hold.Task;
                await hold.Task;
            }

            // The window the request was for: one that closed meanwhile cannot show it, even if another has opened.
            if (window == 0 || !_open.Contains(device) || _windows[device] != window || EditorGenerationOf(device) != generation || !HasHeader)
            {
                return false;
            }

            Headers[device] = header;
            return true;
        }

        public void Click(DeviceId device, PluginEditorButton button, bool on, uint? time = null, long? generation = null)
        {
            var stamp = Stamp(device, time, generation);
            if (button == PluginEditorButton.Keys && stamp.Generation > 0 && stamp.Generation == EditorGenerationOf(device))
            {
                EditorGlobalInputAccepted?.Invoke(this, new AcceptedPluginEditorInput(device, false, on, stamp, _openOutcomes[stamp.Generation].Task));
            }

            EditorButtonClicked?.Invoke(this, (device, button, on, stamp));
        }

        public event EventHandler? HostingChanged;

        public bool IsEditorOpen(DeviceId device) => _open.Contains(device);

        public long EditorGenerationOf(DeviceId device) => _generations.GetValueOrDefault(device);

        public async Task<string?> OpenEditorAsync(DeviceId device, CancellationToken cancellationToken = default)
        {
            var beforeGenerationChange = BeforeGenerationChange;
            BeforeGenerationChange = null;
            beforeGenerationChange?.Invoke();
            var generation = ++_nextGeneration;
            var outcome = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _openOutcomes[generation] = outcome;
            _generations[device] = generation;
            var hold = OpenHold;
            OpenHold = null;
            var error = OpenError;
            OpenError = null;
            var completed = false;
            try
            {
                if (hold is not null)
                {
                    await hold.Task;
                }

                if (error is not null)
                {
                    return error;
                }

                if (EditorGenerationOf(device) != generation)
                {
                    if (AckRetiredOpen)
                    {
                        completed = true;
                        outcome.TrySetResult(true);
                        return null;
                    }

                    return "Editor replaced.";
                }

                _open.Add(device);
                _windows[device] = _windows.GetValueOrDefault(device) + 1;
                Visible[device] = true;
                KeysToHost[device] = false;
                completed = true;
                outcome.TrySetResult(true);
                return null;
            }
            finally
            {
                outcome.TrySetResult(false);
                if (!completed && EditorGenerationOf(device) == generation)
                {
                    _open.Remove(device);
                    _generations.Remove(device);
                }
            }
        }

        public bool CanHide { get; set; } = true;

        public async Task<bool> SetEditorVisibleAsync(DeviceId device, bool visible, CancellationToken cancellationToken = default)
        {
            VisibilityRequests++;
            if (!visible && !CanHide)
            {
                return false;
            }

            var hold = Hold;
            Hold = null;
            var generation = EditorGenerationOf(device);
            var work = hold is null ? Task.CompletedTask : hold.Task;
            _pending = work;
            await work;
            if (!_open.Contains(device) || EditorGenerationOf(device) != generation)
            {
                return false;
            }

            Visible[device] = visible;
            return true;
        }

        public async Task<bool> SetEditorKeyboardAsync(DeviceId device, bool toHost, CancellationToken cancellationToken = default)
        {
            KeyboardRequests[device] = KeyboardRequests.GetValueOrDefault(device) + 1;
            var window = _open.Contains(device) ? _windows[device] : 0;
            var generation = EditorGenerationOf(device);
            var hold = KeyboardHold;
            KeyboardHold = null;
            if (hold is not null)
            {
                _pending = hold.Task;
                await hold.Task;
            }

            if (!_open.Contains(device) || window != _windows[device] || EditorGenerationOf(device) != generation || !CanRoute || (toHost && Unroutable.Contains(device)) || (!toHost && !CanReturnKeys))
            {
                return false;
            }

            KeysToHost[device] = toHost;
            if (FailAfterApply.Remove(device))
            {
                return false;
            }

            return true;
        }

        public async Task Settled()
        {
            await _pending;
            await Task.Yield();
        }

        public void Key(DeviceId device, PluginEditorKey key, uint? time = null, long? generation = null) =>
            EditorKeyPressed?.Invoke(this, (device, key, Stamp(device, time, generation)));

        public void CapsLock(DeviceId device, bool isOn, uint? time = null, long? generation = null)
        {
            var stamp = Stamp(device, time, generation);
            if (stamp.Generation > 0 && stamp.Generation == EditorGenerationOf(device))
            {
                EditorGlobalInputAccepted?.Invoke(this, new AcceptedPluginEditorInput(device, true, isOn, stamp, _openOutcomes[stamp.Generation].Task));
            }

        }

        public Action AcceptCapsLock(DeviceId device, bool isOn, uint time)
        {
            var stamp = Stamp(device, time, null);
            var opened = _openOutcomes[stamp.Generation].Task;
            return () => EditorGlobalInputAccepted?.Invoke(this, new AcceptedPluginEditorInput(device, true, isOn, stamp, opened));
        }

        public Action AcceptKeysClick(DeviceId device, bool on, uint time)
        {
            var stamp = Stamp(device, time, null);
            var opened = _openOutcomes[stamp.Generation].Task;
            return () => EditorGlobalInputAccepted?.Invoke(this, new AcceptedPluginEditorInput(device, false, on, stamp, opened));
        }

        public void PublishAccepted(AcceptedPluginEditorInput accepted) =>
            EditorGlobalInputAccepted?.Invoke(this, accepted);

        private PluginEditorInputStamp Stamp(DeviceId device, uint? time, long? generation) =>
            new(time ?? ++_time, generation ?? EditorGenerationOf(device), ++_sequence);

        public void Close(DeviceId device)
        {
            _open.Remove(device);
            _generations.Remove(device);
            StatusChanged?.Invoke(this, device);
        }

        public async Task CloseWhileWorkerPending(DeviceId device, Task workerClose)
        {
            Close(device);
            await workerClose;
        }

        public void RaiseHostingChanged() => HostingChanged?.Invoke(this, EventArgs.Empty);
    }
}
