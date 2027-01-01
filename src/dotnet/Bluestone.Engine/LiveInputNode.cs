using System.Diagnostics;
using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal.Live;

namespace Bluestone.Engine;

/// <summary>A graph event source that drains one track's prepared live-input mailbox.</summary>
internal sealed class LiveInputNode : EventNode
{
    private const int Channels = 16;
    private const int NotesPerChannel = 128;
    private const int ReleaseEvents = Channels * (NotesPerChannel + 1);
    private const int Capacity = 512;
    private readonly LiveIngressMailbox _mailbox;
    private readonly LiveMeter _meter;
    private readonly bool[] _heldNotes = new bool[Channels * NotesPerChannel];
    private readonly bool[] _heldSustain = new bool[Channels];
    private int _releaseCursor;
    private bool _releaseActive;
    private int _releaseFrames;

    internal LiveInputNode(LiveIngressMailbox mailbox, LiveMeter meter)
        : base($"Live input {mailbox.Source}", Capacity)
    {
        _mailbox = mailbox;
        _meter = meter;
    }

    /// <summary>The prepared live path's additional latency to its first instrument output.</summary>
    internal int AdditionalLatencyFrames
    {
        get => Volatile.Read(ref _releaseFrames);
        set => Volatile.Write(ref _releaseFrames, Math.Max(0, value));
    }

    internal void Activate() => _mailbox.Activate();

    internal void Retire() => _mailbox.Retire();

    protected override int Process(in AudioRenderContext context, ReadOnlySpan<PluginEvent> input, Span<PluginEvent> output)
    {
        var count = 0;
        while (count < output.Length && _mailbox.TryRead(out var item))
        {
            var state = _mailbox.State;
            if (item.Source != _mailbox.Source || item.State != state || (state & 1) != 0
                || !LiveEvent.TryFromMidi(0, item.Status, item.Data1, item.Data2, out var live))
            {
                continue;
            }

            if (live.Kind == LiveEventKind.NoteOn && context.HeardTimestamp != 0)
            {
                var modeledHeard = context.HeardTimestamp
                    + ((long)AdditionalLatencyFrames * Stopwatch.Frequency / context.SampleRate);
                _meter.RecordModel(LiveModelCapture.ToStopwatchTicks(item.Timestamp), modeledHeard);
                var heard = Stopwatch.GetElapsedTime(0, context.HeardTimestamp)
                    + TimeSpan.FromSeconds((double)AdditionalLatencyFrames / context.SampleRate);
                _meter.Record(heard - TimeSpan.FromTicks(item.Timestamp));
            }

            if (LivePluginEvents.ToPlugin(live, 0) is { } pluginEvent)
            {
                TrackHeld(live);
                output[count++] = pluginEvent;
            }
        }

        if (!_mailbox.ReleasePending)
        {
            return count;
        }

        if (!_releaseActive)
        {
            _releaseCursor = 0;
            _releaseActive = true;
        }

        if (!_mailbox.IsEmpty)
        {
            return count;
        }

        while (count < output.Length && _releaseCursor < ReleaseEvents)
        {
            var item = _releaseCursor++;
            if (item < Channels)
            {
                if (_heldSustain[item])
                {
                    _heldSustain[item] = false;
                    output[count++] = PluginEvent.ControlChange(0, item, 64, 0);
                }
            }
            else
            {
                var note = item - Channels;
                if (_heldNotes[note])
                {
                    _heldNotes[note] = false;
                    output[count++] = PluginEvent.NoteOff(0, note / NotesPerChannel, note % NotesPerChannel, 64);
                }
            }
        }

        if (_releaseCursor >= ReleaseEvents)
        {
            _mailbox.CompleteRelease();
            _releaseCursor = 0;
            _releaseActive = false;
        }

        return count;
    }

    private void TrackHeld(in LiveEvent live)
    {
        if (live.IsNoteOn)
        {
            _heldNotes[live.NoteSlot] = true;
        }
        else if (live.IsNoteOff)
        {
            _heldNotes[live.NoteSlot] = false;
        }
        else if (live.Kind == LiveEventKind.ControlChange && live.Data1 == 64)
        {
            _heldSustain[live.Channel] = live.Data2 >= 64;
        }
        else if (live.Kind == LiveEventKind.ControlChange && live.Data1 == 121)
        {
            _heldSustain[live.Channel] = false;
        }
        else if (live.Kind == LiveEventKind.ControlChange && live.Data1 is 120 or 123)
        {
            Array.Clear(_heldNotes, live.Channel * NotesPerChannel, NotesPerChannel);
        }
    }
}
