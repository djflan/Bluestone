using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Desktop.Views;
using Bluestone.Domain.Sequencing;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Presentation;

namespace Bluestone.Tests.Ui;

/// <summary>Keys from a plugin editor that sends its keys to Bluestone: mapped from HID usages and handled like typed keys.</summary>
public sealed class EditorKeyForwardingTests
{
    [Fact]
    public void HidUsages_MapToTheKeysAndPhysicalKeysBluestoneReads()
    {
        Assert.Equal((Key.A, PhysicalKey.A), MainWindow.ToAvalonia(4));
        Assert.Equal((Key.Z, PhysicalKey.Z), MainWindow.ToAvalonia(29));
        Assert.Equal((Key.D1, PhysicalKey.Digit1), MainWindow.ToAvalonia(30));
        Assert.Equal((Key.D9, PhysicalKey.Digit9), MainWindow.ToAvalonia(38));
        Assert.Equal((Key.D0, PhysicalKey.Digit0), MainWindow.ToAvalonia(39));
        Assert.Equal((Key.Space, PhysicalKey.Space), MainWindow.ToAvalonia(44));
        Assert.Equal((Key.OemTilde, PhysicalKey.Backquote), MainWindow.ToAvalonia(53));
        Assert.Equal((Key.F12, PhysicalKey.F12), MainWindow.ToAvalonia(69));
        Assert.Equal((Key.Up, PhysicalKey.ArrowUp), MainWindow.ToAvalonia(82));
        Assert.Null(MainWindow.ToAvalonia(57));
        for (var usage = 4; usage <= 29; usage++)
        {
            var letter = (char)('A' + usage - 4);
            Assert.Equal(Enum.Parse<Key>(letter.ToString()), MainWindow.ToAvalonia(usage)!.Value.Key);
        }
    }

    [Fact]
    public Task AForwardedKey_ReachesBluestonesShortcuts() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(new ProjectSession());
        Assert.False(app.Session.Project.Loop.IsEnabled);

        // L (HID usage 15) pressed and released in an editor whose keys go to Bluestone.
        app.Window.RaiseEditorKey(new PluginEditorKey(15, 0, Down: true, Repeat: false));
        app.Window.RaiseEditorKey(new PluginEditorKey(15, 0, Down: false, Repeat: false));
        app.Settle();

        Assert.True(app.Session.Project.Loop.IsEnabled);
    });

    [Fact]
    public Task CapsLock_SetsMidiWithoutReassertingAnUnchangedState_AndBackquoteDoesNotToggle() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = true;
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(keyboard: keyboard, capsLockReader: () => caps, inputTimestampReader: () => ++time);

        Assert.True(keyboard.IsEnabled);
        keyboard.ToggleCommand.Execute(null);
        Assert.False(keyboard.IsEnabled);

        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.False(keyboard.IsEnabled);

        caps = false;
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.False(keyboard.IsEnabled);

        caps = true;
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.True(keyboard.IsEnabled);

        app.Window.KeyPress(Key.OemTilde, RawInputModifiers.None, PhysicalKey.Backquote, null);
        app.Window.KeyRelease(Key.OemTilde, RawInputModifiers.None, PhysicalKey.Backquote, null);
        Assert.True(keyboard.IsEnabled);
    });

    [Fact]
    public Task CapsLock_UpdatesDuringTextEditing_WithoutPlayingNotes() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(keyboard: keyboard, capsLockReader: () => caps, inputTimestampReader: () => ++time);
        await app.OpenTempoEditorAsync();

        var textBox = app.Find<TextBox>("TempoBox");
        var top = TopLevel.GetTopLevel(textBox)!;
        caps = true;
        top.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        top.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.True(keyboard.IsEnabled);

        top.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        top.KeyRelease(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        Assert.False(keyboard.IsSounding);
        Assert.True(keyboard.IsEnabled);
    });

    [Fact]
    public Task CapsLock_InAnotherBluestoneWindow_UpdatesTheGlobalState() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(keyboard: keyboard, capsLockReader: () => caps, inputTimestampReader: () => ++time);
        var other = new Window { Content = new TextBox() };
        other.Show(app.Window);
        try
        {
            caps = true;
            other.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
            Assert.True(keyboard.IsEnabled);

            other.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
            Assert.False(keyboard.IsSounding);
        }
        finally
        {
            other.Close();
        }
    });

    [Fact]
    public Task CapsLock_SlowSystemReadDoesNotBlockUi_AndPreservesButtonOrdering() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader();
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;

        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard,
            capsLockReader: reader.Read,
            capsLockReaderMayBlock: true,
            inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == false);
        reader.State = true;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));

        var readsWhileBlocked = reader.ReadCount;
        keyboard.ToggleCommand.Execute(null);
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.True(keyboard.IsEnabled);
        var activations = 0;
        app.Window.Activated += (_, _) => activations++;
        var other = new Window();
        other.Show();
        app.Window.Activate();
        await WaitForAsync(() => activations > 0);
        other.Close();
        await WaitForAsync(() => app.ViewModel.Messages.Any(message =>
            message.Text.Contains("Reading Caps Lock is delayed", StringComparison.Ordinal)));
        Assert.Equal(readsWhileBlocked, reader.ReadCount);

        reader.Release();
        await WaitForAsync(() => keyboard.ObservedCapsLock == true);
        Assert.False(keyboard.IsEnabled);
    });

    [Fact]
    public Task CapsLock_NoteDuringAReadIsReportedAndTheNextPressWorks() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader();
        var keyboard = new ComputerKeyboardViewModel(provider);
        var session = new ProjectSession();
        session.Execute(ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "Test", [])));
        uint time = 0;

        await using var app = await AppUnderTest.OpenAsync(
            session,
            keyboard: keyboard,
            capsLockReader: reader.Read,
            capsLockReaderMayBlock: true,
            inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == false);
        TrackInspectorTests.SelectTrack(app, 0);
        reader.State = true;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));

        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.Window.KeyPress(Key.D, RawInputModifiers.None, PhysicalKey.D, "d");
        app.Window.KeyRelease(Key.D, RawInputModifiers.None, PhysicalKey.D, "d");
        Assert.False(keyboard.IsSounding);
        Assert.False(session.Project.Sequence.Tracks[0].IsSoloed);
        reader.Release();
        await WaitForAsync(() => keyboard.ObservedCapsLock == true);
        Assert.False(keyboard.IsSounding);
        Assert.False(session.Project.Sequence.Tracks[0].IsSoloed);
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        Assert.True(keyboard.IsSounding);
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        Assert.False(keyboard.IsSounding);
        Assert.Contains(app.ViewModel.Messages, message =>
            message.Text.Contains("Notes pressed while Caps Lock was being read", StringComparison.Ordinal));
    });

    [Fact]
    public Task CapsLock_QueuedShortcutUsesTheNewDisabledState() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader { State = true };
        var keyboard = new ComputerKeyboardViewModel(provider);
        var session = new ProjectSession();
        session.Execute(ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "Test", [])));
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            session,
            keyboard: keyboard,
            capsLockReader: reader.Read,
            capsLockReaderMayBlock: true,
            inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == true && !app.Window.HasPendingCapsLockRead);
        TrackInspectorTests.SelectTrack(app, 0);
        reader.State = false;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));

        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        Assert.False(session.Project.Sequence.Tracks[0].IsSoloed);
        reader.Release();
        await WaitForAsync(() => keyboard.ObservedCapsLock == false);
        Assert.True(session.Project.Sequence.Tracks[0].IsSoloed);
        Assert.False(keyboard.IsSounding);
    });

    [Fact]
    public Task CapsLock_ReleasedNoteIsReportedInsteadOfReplayedWithCollapsedTiming() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader();
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: reader.Read, capsLockReaderMayBlock: true, inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == false && !app.Window.HasPendingCapsLockRead);
        reader.State = true;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");

        reader.Release();
        await WaitForAsync(() => !app.Window.HasPendingCapsLockRead);
        Assert.False(keyboard.IsSounding);
        Assert.Equal(ComputerKeyboardViewModel.NoNote, keyboard.LastNoteText);
        Assert.Contains(app.ViewModel.Messages, message =>
            message.Text.Contains("Notes pressed while Caps Lock was being read", StringComparison.Ordinal));
    });

    [Fact]
    public Task CapsLock_AlreadyHeldKeyDoesNotRetriggerAfterItsRelease() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader { State = true };
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: reader.Read, capsLockReaderMayBlock: true, inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == true && !app.Window.HasPendingCapsLockRead);
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        Assert.True(keyboard.IsSounding);
        var soundingChanges = 0;
        keyboard.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ComputerKeyboardViewModel.IsSounding))
            {
                soundingChanges++;
            }
        };
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        reader.Release();
        await WaitForAsync(() => !app.Window.HasPendingCapsLockRead);
        Assert.False(keyboard.IsSounding);
        Assert.Equal(1, soundingChanges);
    });

    [Fact]
    public Task CapsLock_DroppedWaitingNoteDoesNotLeaveAnotherHeldNoteSounding() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader { State = true };
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: reader.Read, capsLockReaderMayBlock: true, inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == true && !app.Window.HasPendingCapsLockRead);
        app.Window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        reader.Release();
        await WaitForAsync(() => !app.Window.HasPendingCapsLockRead);

        Assert.True(keyboard.IsSounding);
        app.Window.KeyRelease(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        Assert.False(keyboard.IsSounding);
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
    });

    [Fact]
    public Task CapsLock_DiscardedReleasedOctaveKeyDoesNotSuppressItsNextPress() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader();
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: reader.Read, capsLockReaderMayBlock: true, inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == false && !app.Window.HasPendingCapsLockRead);
        reader.State = true;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        app.Window.KeyPress(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
        app.Window.KeyRelease(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
        app.Window.KeyPress(Key.F12, RawInputModifiers.None, PhysicalKey.F12, null);
        reader.Release();
        await WaitForAsync(() => !app.Window.HasPendingCapsLockRead);

        var octave = keyboard.Octave;
        app.Window.KeyPress(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
        app.Window.KeyRelease(Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
        Assert.Equal(octave - 1, keyboard.Octave);
    });

    [Fact]
    public Task CapsLock_RepeatedOctaveKeysArePreservedWhileReading() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader { State = true };
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: reader.Read, capsLockReaderMayBlock: true, inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == true && !app.Window.HasPendingCapsLockRead);
        var octave = keyboard.Octave;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        app.Window.KeyPress(Key.X, RawInputModifiers.None, PhysicalKey.X, "x");
        app.Window.KeyPress(Key.X, RawInputModifiers.None, PhysicalKey.X, "x");
        app.Window.KeyRelease(Key.X, RawInputModifiers.None, PhysicalKey.X, "x");
        reader.Release();
        await WaitForAsync(() => !app.Window.HasPendingCapsLockRead);
        Assert.Equal(octave + 2, keyboard.Octave);
    });

    [Fact]
    public Task CapsLock_WaitingNoteIsNotDeliveredToANewRecordTarget() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader();
        var keyboard = new ComputerKeyboardViewModel(provider);
        var session = new ProjectSession();
        session.Execute(ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "First", [])));
        session.Execute(ProjectCommands.AddTrack(Track.FromEvents(TrackId.New(), "Second", [])));
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            session, keyboard: keyboard, capsLockReader: reader.Read, capsLockReaderMayBlock: true, inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == false && !app.Window.HasPendingCapsLockRead);
        TrackInspectorTests.SelectTrack(app, 0);
        reader.State = true;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.ViewModel.Select(app.ViewModel.Tracks[1]);
        reader.Release();
        await WaitForAsync(() => !app.Window.HasPendingCapsLockRead);

        Assert.False(keyboard.IsSounding);
        Assert.Contains(app.ViewModel.Messages, message =>
            message.Text.Contains("input context changed", StringComparison.Ordinal));
    });

    [Fact]
    public Task CapsLock_OverflowReportsDroppedKeysAndAllowsAButtonOverride() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader();
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard,
            capsLockReader: reader.Read,
            capsLockReaderMayBlock: true,
            inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == false && !app.Window.HasPendingCapsLockRead);
        reader.State = true;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 32; i++)
        {
            app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
            app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        }
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");

        Assert.Contains(app.ViewModel.Messages, message =>
            message.Text.Contains("Too many keyboard inputs were waiting", StringComparison.Ordinal));
        keyboard.ToggleCommand.Execute(null);
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        Assert.False(keyboard.IsSounding);
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        Assert.True(keyboard.IsSounding);
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        reader.Release();
        await WaitForAsync(() => !app.Window.HasPendingCapsLockRead);
        Assert.True(keyboard.IsEnabled);
        Assert.False(keyboard.IsSounding);
    });

    [Fact]
    public Task CapsLock_StalledReadDropsWaitingNotesAndAllowsAButtonOverride() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader();
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;

        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard,
            capsLockReader: reader.Read,
            capsLockReaderMayBlock: true,
            inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == false && !app.Window.HasPendingCapsLockRead);
        reader.State = true;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");

        await WaitForAsync(() => app.ViewModel.Messages.Any(message =>
            message.Text.Contains("Keyboard input waiting for Caps Lock was not applied", StringComparison.Ordinal)));
        Assert.False(keyboard.IsSounding);
        keyboard.ToggleCommand.Execute(null);
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        Assert.True(keyboard.IsSounding);
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        Assert.False(keyboard.IsSounding);

        reader.Release();
        await WaitForAsync(() => !app.Window.HasPendingCapsLockRead);
        Assert.True(keyboard.IsEnabled);
        Assert.Equal(false, keyboard.ObservedCapsLock);
    });

    [Fact]
    public Task CapsLock_OverlappingChangesDiscardAnObsoleteReadAndReportUncertainty() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        await using var reader = new SlowCapsLockReader();
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;

        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard,
            capsLockReader: reader.Read,
            capsLockReaderMayBlock: true,
            inputTimestampReader: () => ++time);
        await WaitForAsync(() => keyboard.ObservedCapsLock == false);
        reader.State = true;
        reader.BlockNext();
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        await reader.Started.WaitAsync(TimeSpan.FromSeconds(10));
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        keyboard.ToggleCommand.Execute(null);
        app.Window.KeyPress(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");

        reader.State = false;
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        app.Window.KeyRelease(Key.S, RawInputModifiers.None, PhysicalKey.S, "s");
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        reader.State = true;
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.Contains(app.ViewModel.Messages, message =>
            message.Text.Contains("previous state was still being read", StringComparison.Ordinal));
        Assert.Contains(app.ViewModel.Messages, message =>
            message.Text.Contains("keyboard input", StringComparison.OrdinalIgnoreCase)
            && message.Text.Contains("Caps Lock changed again", StringComparison.Ordinal));

        reader.Release();
        await WaitForAsync(() => keyboard.ObservedCapsLock == true);
        Assert.True(keyboard.IsEnabled);
        Assert.False(keyboard.IsSounding);
    });

    [Fact]
    public Task CapsLock_FailedSystemReadIsReportedAndTheButtonStillWorks() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard,
            capsLockReader: () => throw new InvalidOperationException("test reader failed"),
            capsLockReaderMayBlock: true,
            inputTimestampReader: () => ++time);

        await WaitForAsync(() => app.ViewModel.Messages.Any(message =>
            message.Text.Contains("Caps Lock could not be read", StringComparison.Ordinal)));
        keyboard.ToggleCommand.Execute(null);
        Assert.True(keyboard.IsEnabled);
    });

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var timeout = Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        while (!condition())
        {
            Assert.False(timeout.IsCompleted, "The expected UI state was not reached.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private sealed class SlowCapsLockReader : IAsyncDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _state;
        private int _blockNext;
        private int _readCount;

        public bool State { set => Volatile.Write(ref _state, value); }
        public int ReadCount => Volatile.Read(ref _readCount);
        public Task Started => _started.Task;
        public void BlockNext() => Volatile.Write(ref _blockNext, 1);
        public void Release() => _release.Set();

        public bool? Read()
        {
            Interlocked.Increment(ref _readCount);
            var state = Volatile.Read(ref _state);
            if (Interlocked.Exchange(ref _blockNext, 0) == 1)
            {
                _started.TrySetResult();
                try
                {
                    if (!_release.Wait(TimeSpan.FromSeconds(15)))
                    {
                        throw new TimeoutException("The test did not release the Caps Lock read.");
                    }
                }
                finally
                {
                    _finished.TrySetResult();
                }
            }
            return state;
        }

        public async ValueTask DisposeAsync()
        {
            _release.Set();
            if (_started.Task.IsCompleted)
            {
                await _finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            _release.Dispose();
        }
    }

    [Fact]
    public Task AmbiguousInput_IsReportedAndTheKeyboardCanBeUsedAgain() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 0;
        var advance = true;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard,
            capsLockReader: () => false,
            inputTimestampReader: () => advance ? ++time : time);

        keyboard.ToggleCommand.Execute(null);
        Assert.True(keyboard.IsEnabled);
        advance = false;
        keyboard.ToggleCommand.Execute(null);

        Assert.True(keyboard.IsEnabled);
        Assert.Contains(app.ViewModel.Messages, message => message.Text.Contains("could not be ordered", StringComparison.Ordinal));
        Assert.Equal(KeyboardTimelineResult.Applied, keyboard.TimelineStatus);

        advance = true;
        keyboard.ToggleCommand.Execute(null);
        Assert.False(keyboard.IsEnabled);
    });

    [Fact]
    public Task PolledCapsLock_FollowsTheStateWithoutKeyEvents_AndDoesNotReadAgainWhenUnchanged() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        var reads = 0;
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: () => { reads++; return caps; }, inputTimestampReader: () => ++time, pollCapsLock: true, isActive: () => true);
        Assert.False(keyboard.IsEnabled);

        var changes = 0;
        keyboard.PropertyChanged += (_, e) => changes += e.PropertyName == nameof(ComputerKeyboardViewModel.IsEnabled) ? 1 : 0;

        app.Window.PollCapsLockState();
        Assert.False(keyboard.IsEnabled);
        Assert.Equal(0, changes);

        caps = true;
        app.Window.PollCapsLockState();
        Assert.True(keyboard.IsEnabled);
        app.Window.PollCapsLockState();
        Assert.Equal(1, changes);

        caps = false;
        app.Window.PollCapsLockState();
        Assert.False(keyboard.IsEnabled);
        Assert.Equal(2, changes);

        var before = reads;
        app.Window.PollCapsLockState();
        Assert.Equal(before + 1, reads);
    });

    [Fact]
    public Task PolledCapsLock_IsOffOutsideMacOS() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(keyboard: keyboard, capsLockReader: () => caps, inputTimestampReader: () => ++time);

        caps = true;
        app.Window.PollCapsLockState();
        Assert.False(keyboard.IsEnabled);
    });

    [Fact]
    public Task PolledCapsLock_DoesNotReadWhileTheWindowIsInactive() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        var active = false;
        var reads = 0;
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: () => { reads++; return caps; }, inputTimestampReader: () => ++time,
            pollCapsLock: true, isActive: () => active);

        caps = true;
        var before = reads;
        app.Window.PollCapsLockState();
        Assert.Equal(before, reads);
        Assert.False(keyboard.IsEnabled);

        active = true;
        app.Window.PollCapsLockState();
        Assert.True(keyboard.IsEnabled);
    });

    [Fact]
    public Task PolledCapsLock_AfterAKeyEventObservedTheChange_DoesNotToggleAgain() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: () => caps, inputTimestampReader: () => ++time, pollCapsLock: true, isActive: () => true);

        var changes = 0;
        keyboard.PropertyChanged += (_, e) => changes += e.PropertyName == nameof(ComputerKeyboardViewModel.IsEnabled) ? 1 : 0;
        caps = true;
        app.Window.KeyPress(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.True(keyboard.IsEnabled);

        app.Window.PollCapsLockState();
        Assert.True(keyboard.IsEnabled);
        Assert.Equal(1, changes);
    });

    [Fact]
    public Task PolledCapsLock_RapidFlipsWithinOneClockTick_WaitForTheClock_AndDoNotLatchAnAmbiguousTimestamp() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        uint time = 1000;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: () => caps, inputTimestampReader: () => time, pollCapsLock: true, isActive: () => true);

        for (var i = 0; i < 4; i++)
        {
            caps = !caps;
            time += 2;
            app.Window.PollCapsLockState();
            Assert.Equal(caps, keyboard.IsEnabled);

            caps = !caps;
            app.Window.PollCapsLockState();
            app.Window.PollCapsLockState();
            Assert.Equal(KeyboardTimelineResult.Applied, keyboard.TimelineStatus);
            time += 2;
            app.Window.PollCapsLockState();
            Assert.Equal(caps, keyboard.IsEnabled);
        }
    });

    [Fact]
    public Task PolledCapsLock_ThenASnapshotInTheSameClockTick_DoesNotLatchAnAmbiguousTimestamp() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        uint time = 1000;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: () => caps, inputTimestampReader: () => time, pollCapsLock: true, isActive: () => true);

        caps = true;
        time = 1005;
        app.Window.PollCapsLockState();
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.True(keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, keyboard.TimelineStatus);
    });

    [Fact]
    public Task PolledCapsLock_LaterMatchingSnapshotStaysInHistoryForLateReplay() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        uint time = 10;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: () => false, inputTimestampReader: () => time, pollCapsLock: true, isActive: () => true);

        time = 50;
        app.Window.KeyRelease(Key.CapsLock, RawInputModifiers.None, PhysicalKey.CapsLock, null);
        Assert.Equal(KeyboardTimelineResult.Applied, keyboard.ToggleAt(55));
        Assert.Equal(KeyboardTimelineResult.Applied, keyboard.ObserveCapsLock(true, 20, CapsLockObservationKind.Event));
        Assert.True(keyboard.IsEnabled);
    });

    [Fact]
    public Task PolledCapsLock_RunsFromTheFrameTimer() => HeadlessApp.RunAsync(async () =>
    {
        using var provider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(provider);
        var caps = false;
        uint time = 0;
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: keyboard, capsLockReader: () => caps, inputTimestampReader: () => ++time, pollCapsLock: true, isActive: () => true);

        caps = true;
        for (var i = 0; i < 100 && !keyboard.IsEnabled; i++)
        {
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(keyboard.IsEnabled);
    });
}
