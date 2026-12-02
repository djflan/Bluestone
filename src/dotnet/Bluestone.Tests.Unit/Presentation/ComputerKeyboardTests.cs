using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Presentation;

namespace Bluestone.Tests.Unit.Presentation;

public sealed class ComputerKeyboardTests : IDisposable
{
    private readonly ComputerKeyboardProvider _provider = new(new VirtualClock());
    private readonly List<byte[]> _received = [];
    private readonly IMidiInput _input;
    private readonly ComputerKeyboardViewModel _keyboard;

    public ComputerKeyboardTests()
    {
        _input = _provider.OpenInputAsync(ComputerKeyboardProvider.InputId).AsTask().GetAwaiter().GetResult();
        _input.SetReceiver((message, _) => _received.Add(message.ToArray()));
        _keyboard = new ComputerKeyboardViewModel(_provider) { IsEnabled = true };
    }

    public void Dispose()
    {
        _input.Dispose();
        _provider.Dispose();
    }

    [Fact]
    public void Provider_ExposesOneSoftwareInput()
    {
        var endpoint = Assert.Single(_provider.GetEndpoints());
        Assert.Equal(EndpointDirection.Input, endpoint.Direction);
        Assert.Equal(EndpointTransport.Software, endpoint.Transport);
    }

    [Fact]
    public void Press_SendsNoteOnFromMiddleC_AndReleaseSendsNoteOff()
    {
        _keyboard.Press(0);
        _keyboard.Release(0);

        Assert.Equal([[0x90, 60, 100], [0x80, 60, 0]], _received);
    }

    [Fact]
    public void Press_IgnoresAutoRepeat()
    {
        _keyboard.Press(4);
        _keyboard.Press(4);

        Assert.Single(_received);
        Assert.True(_keyboard.IsSounding);
    }

    [Fact]
    public void Release_AfterOctaveChange_StopsTheNoteThatStarted()
    {
        _keyboard.Press(0);
        _keyboard.OctaveUpCommand.Execute(null);
        _keyboard.Release(0);

        Assert.Equal([0x80, 60, 0], _received[^1]);
    }

    [Fact]
    public void Velocity_IsAdjustableAndClamped()
    {
        _keyboard.VelocityUpCommand.Execute(null);
        _keyboard.VelocityUpCommand.Execute(null);
        _keyboard.VelocityUpCommand.Execute(null);
        Assert.Equal(127, _keyboard.Velocity);

        _keyboard.Velocity = 0;
        Assert.Equal(1, _keyboard.Velocity);

        _keyboard.Velocity = 64;
        _keyboard.Press(0);
        Assert.Equal(64, _received[^1][2]);
    }

    [Fact]
    public void Octave_IsClamped()
    {
        for (var i = 0; i < 20; i++)
        {
            _keyboard.OctaveDownCommand.Execute(null);
        }

        Assert.Equal(ComputerKeyboardViewModel.MinOctave, _keyboard.Octave);
        Assert.Equal("C-2", _keyboard.OctaveText);
    }

    [Fact]
    public void Notes_UseTheSourceChannel_AndReleaseOnTheChannelTheyStarted()
    {
        var channel = 2;
        _keyboard.ChannelSource = () => channel;
        _keyboard.Press(0);
        channel = 5;
        _keyboard.Release(0);

        Assert.Equal([[0x92, 60, 100], [0x82, 60, 0]], _received);
        Assert.Equal("3", _keyboard.ChannelText);
    }

    [Fact]
    public void Disabling_ReleasesHeldNotes_AndIgnoresPresses()
    {
        _keyboard.Press(0);
        _keyboard.Press(7);
        _keyboard.IsEnabled = false;

        Assert.False(_keyboard.IsSounding);
        Assert.Equal(2, _received.Count(m => m[0] == 0x80));

        _keyboard.Press(0);
        Assert.Equal(4, _received.Count);
    }

    [Fact]
    public void CapsSnapshots_InitializeAndOnlyOverrideButtonsWhenPhysicalStateChanges()
    {
        _keyboard.ObserveCapsLock(false);
        Assert.False(_keyboard.IsEnabled);

        _keyboard.ToggleCommand.Execute(null);
        _keyboard.ObserveCapsLock(false);
        Assert.True(_keyboard.IsEnabled);

        _keyboard.ObserveCapsLock(true);
        Assert.True(_keyboard.IsEnabled);
        _keyboard.Press(0);
        _keyboard.ObserveCapsLock(false);
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal([0x80, 60, 0], _received[^1]);
        _keyboard.ToggleCommand.Execute(null);
        _keyboard.ObserveCapsLock(false);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public void TimestampedHistory_ReplaysReversedCapsAroundButtonOverride()
    {
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot));
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ObserveCapsLock(false, 40, CapsLockObservationKind.Event));
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ToggleAt(30));
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ObserveCapsLock(true, 20, CapsLockObservationKind.Event));

        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ToggleAt(50));
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ObserveCapsLock(false, 60, CapsLockObservationKind.Snapshot));
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public void TimestampedHistory_AllDeliveryOrdersPreservePhysicalChangesAndOverrides()
    {
        for (var a = 0; a < 4; a++)
        {
            for (var b = 0; b < 4; b++)
            {
                for (var c = 0; c < 4; c++)
                {
                    for (var d = 0; d < 4; d++)
                    {
                        int[] order = [a, b, c, d];
                        if (order.Distinct().Count() != 4)
                        {
                            continue;
                        }

                        var keyboard = new ComputerKeyboardViewModel(_provider);
                        foreach (var item in order)
                        {
                            var result = item switch
                            {
                                0 => keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot),
                                1 => keyboard.ObserveCapsLock(true, 20, CapsLockObservationKind.Event),
                                2 => keyboard.ToggleAt(30),
                                _ => keyboard.ObserveCapsLock(false, 40, CapsLockObservationKind.Event),
                            };
                            Assert.Equal(KeyboardTimelineResult.Applied, result);
                        }

                        Assert.False(keyboard.IsEnabled);
                        Assert.Equal(KeyboardTimelineResult.Applied, keyboard.ToggleAt(50));
                        Assert.Equal(KeyboardTimelineResult.Applied, keyboard.ObserveCapsLock(false, 60, CapsLockObservationKind.Snapshot));
                        Assert.True(keyboard.IsEnabled);
                    }
                }
            }
        }
    }

    [Fact]
    public void TimestampedHistory_RetainsDuplicatesForLateReplay()
    {
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _keyboard.ObserveCapsLock(false, 40, CapsLockObservationKind.Event);
        _keyboard.ObserveCapsLock(false, 50, CapsLockObservationKind.Snapshot);
        _keyboard.ToggleAt(30);
        _keyboard.ObserveCapsLock(true, 20, CapsLockObservationKind.Event);

        Assert.False(_keyboard.IsEnabled);
        _keyboard.ToggleAt(60);
        _keyboard.ObserveCapsLock(false, 70, CapsLockObservationKind.Event);
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public void TimestampedHistory_OrdersEventsAcrossClockWrap()
    {
        _keyboard.ObserveCapsLock(false, uint.MaxValue - 9, CapsLockObservationKind.Snapshot);
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Event);
        _keyboard.ToggleAt(5);
        _keyboard.ObserveCapsLock(true, uint.MaxValue - 4, CapsLockObservationKind.Event);

        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
    }

    [Fact]
    public void TimestampedHistory_ReportsEqualTimestampsAndRequiresReset()
    {
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        Assert.Equal(KeyboardTimelineResult.AmbiguousTimestamp, _keyboard.ToggleAt(10));
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.AmbiguousTimestamp, _keyboard.TimelineStatus);
        Assert.Equal(KeyboardTimelineResult.RequiresReset, _keyboard.ToggleAt(11));

        _keyboard.ResetTimestampedHistory(20, false, false);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ToggleAt(21));
        Assert.True(_keyboard.IsEnabled);
    }

    [Fact]
    public void TimestampedHistory_RejectsHalfRangeAndAmbiguousSpans()
    {
        _keyboard.ObserveCapsLock(false, 0, CapsLockObservationKind.Snapshot);
        Assert.Equal(KeyboardTimelineResult.AmbiguousTimestamp, _keyboard.ToggleAt(0x80000000));

        var keyboard = new ComputerKeyboardViewModel(_provider);
        keyboard.ObserveCapsLock(false, 0, CapsLockObservationKind.Snapshot);
        Assert.Equal(KeyboardTimelineResult.Applied, keyboard.ToggleAt(0x7fffffff));
        Assert.Equal(KeyboardTimelineResult.AmbiguousTimestamp, keyboard.ToggleAt(uint.MaxValue));
    }

    [Fact]
    public void TimestampedHistory_RejectsInputsAtOrBeforeARecoveryCheckpoint()
    {
        _keyboard.ResetTimestampedHistory(100, false, true);
        Assert.Equal(KeyboardTimelineResult.StaleTimestamp, _keyboard.ObserveCapsLock(true, 99, CapsLockObservationKind.Event));
        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.RequiresReset, _keyboard.ToggleAt(101));

        _keyboard.ResetTimestampedHistory(100, false, true);
        Assert.Equal(KeyboardTimelineResult.AmbiguousTimestamp, _keyboard.ToggleAt(100));
    }

    [Fact]
    public void TimestampedHistory_CompactsOldInputsWithoutDroppingTheNextAction()
    {
        for (uint timestamp = 1; timestamp <= ComputerKeyboardViewModel.TimestampedHistoryCapacity; timestamp++)
        {
            Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ObserveCapsLock(false, timestamp, CapsLockObservationKind.Snapshot));
        }

        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ToggleAt(257));
        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ObserveCapsLock(true, 258, CapsLockObservationKind.Event));
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ObserveCapsLock(false, 259, CapsLockObservationKind.Event));
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.TimelineStatus);
        Assert.Equal(KeyboardTimelineResult.StaleTimestamp, _keyboard.ToggleAt(2));
    }

    [Fact]
    public void TimestampedHistory_CompactionPreservesLateReplayAcrossClockWrap()
    {
        for (uint offset = 0; offset < ComputerKeyboardViewModel.TimestampedHistoryCapacity; offset++)
        {
            Assert.Equal(KeyboardTimelineResult.Applied,
                _keyboard.ObserveCapsLock(false, uint.MaxValue - 255 + offset, CapsLockObservationKind.Snapshot));
        }

        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ToggleAt(1));
        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.Applied, _keyboard.ObserveCapsLock(true, 0, CapsLockObservationKind.Event));
        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.StaleTimestamp, _keyboard.ToggleAt(uint.MaxValue - 256));
    }

    [Fact]
    public void TimestampedHistory_ReportsUntimestampedChanges()
    {
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _keyboard.ToggleCommand.Execute(null);

        Assert.True(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.UnsequencedChange, _keyboard.TimelineStatus);
        Assert.Equal(KeyboardTimelineResult.RequiresReset, _keyboard.ObserveCapsLock(true, 20, CapsLockObservationKind.Event));
    }

    [Fact]
    public void TimestampedHistory_ReportsAnUntimestampedDuplicateSnapshot()
    {
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _keyboard.ObserveCapsLock(false);

        Assert.False(_keyboard.IsEnabled);
        Assert.Equal(KeyboardTimelineResult.UnsequencedChange, _keyboard.TimelineStatus);
        Assert.Equal(KeyboardTimelineResult.RequiresReset, _keyboard.ToggleAt(20));
    }

    [Fact]
    public void TimestampedHistory_ResetToOffReleasesHeldNotes()
    {
        _keyboard.Press(0);

        _keyboard.ResetTimestampedHistory(10, false, false);

        Assert.False(_keyboard.IsSounding);
        Assert.Equal([[0x90, 60, 100], [0x80, 60, 0]], _received);
    }

    [Fact]
    public void TimestampedHistory_LateOffReleasesHeldNotesWithoutReplayingNoteOns()
    {
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _keyboard.ObserveCapsLock(true, 20, CapsLockObservationKind.Event);
        _keyboard.Press(0);

        _keyboard.ObserveCapsLock(false, 30, CapsLockObservationKind.Event);

        Assert.False(_keyboard.IsEnabled);
        Assert.False(_keyboard.IsSounding);
        Assert.Equal([[0x90, 60, 100], [0x80, 60, 0]], _received);
    }

    [Fact]
    public void TimestampedHistory_LateOffThenOnReleasesNotesWithoutReplayingNoteOns()
    {
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _keyboard.ObserveCapsLock(true, 20, CapsLockObservationKind.Event);
        _keyboard.ObserveCapsLock(true, 40, CapsLockObservationKind.Event);
        _keyboard.Press(0);

        _keyboard.ObserveCapsLock(false, 30, CapsLockObservationKind.Event);

        Assert.True(_keyboard.IsEnabled);
        Assert.False(_keyboard.IsSounding);
        Assert.Equal([[0x90, 60, 100], [0x80, 60, 0]], _received);
    }

    [Fact]
    public void TimestampedHistory_DuplicateDoesNotReleaseANewNote()
    {
        _keyboard.ObserveCapsLock(false, 10, CapsLockObservationKind.Snapshot);
        _keyboard.ObserveCapsLock(true, 20, CapsLockObservationKind.Event);
        _keyboard.ObserveCapsLock(false, 30, CapsLockObservationKind.Event);
        _keyboard.ObserveCapsLock(true, 40, CapsLockObservationKind.Event);
        _keyboard.Press(0);

        _keyboard.ObserveCapsLock(true, 50, CapsLockObservationKind.Snapshot);

        Assert.True(_keyboard.IsSounding);
        Assert.Single(_received);
    }
}
