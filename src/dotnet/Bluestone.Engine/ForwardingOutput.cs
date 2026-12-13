using Bluestone.Engine.Protocol;
using Bluestone.Midi.Endpoints;

namespace Bluestone.Engine;

/// <summary>
/// An output only Bluestone can reach (its monitor and test buses, its own virtual ports): what the engine sends here
/// goes back to Bluestone through the <see cref="OutboundRing"/>, which sends it on. Not real-time beyond the engine,
/// which is fine for those endpoints. Sending allocates nothing.
/// </summary>
internal sealed class ForwardingOutput(int handle, EndpointDescriptor endpoint, OutboundRing ring) : IMidiOutput
{
    private const int ReleaseBytes = 17 + 3;
    private readonly int[] _notes = new int[16 * 128];
    private readonly bool[] _pedals = new bool[16];
    private int _outstandingNotes;
    private int _outstandingPedals;
    private volatile bool _closed;

    public EndpointDescriptor Endpoint { get; } = endpoint;

    public EndpointState State => _closed ? EndpointState.Closed : EndpointState.Open;

    public event EventHandler<EndpointStateChangedEventArgs>? StateChanged
    {
        add { }
        remove { }
    }

    public SendResult Send(ReadOnlySpan<byte> message, MidiTimestamp timestamp)
    {
        if (message.IsEmpty || message.Length > EngineLimits.MaxMidiMessageBytes)
        {
            return SendResult.Rejected;
        }

        // After the open-time sweep, tracked sends are serialized by Playback; direct control sends are non-channel.
        // Disposal follows the playback barrier.
        if (_closed)
        {
            return SendResult.Closed;
        }

        var reserve = 0;
        var release = 0;
        var channel = -1;
        var note = -1;
        var noteOn = false;
        var noteOff = false;
        var pedalDown = false;
        var pedalUp = false;
        var resetNotes = false;
        var resetNoteCount = 0;
        if (message.Length == 3 && message[0] is >= 0x80 and < 0xF0 && message[1] < 128 && message[2] < 128)
        {
            channel = message[0] & 0x0F;
            var command = message[0] & 0xF0;
            if (command == 0x90 && message[2] != 0)
            {
                note = (channel * 128) + message[1];
                noteOn = true;
                reserve = ReleaseBytes;
            }
            else if (command == 0x80 || command == 0x90 && message[2] == 0)
            {
                note = (channel * 128) + message[1];
                noteOff = _notes[note] > 0;
                release = noteOff ? ReleaseBytes : 0;
            }
            else if (command == 0xB0 && message[1] == 64)
            {
                if (message[2] >= 64 && !_pedals[channel])
                {
                    pedalDown = true;
                    reserve = ReleaseBytes;
                }
                else if (message[2] < 64 && _pedals[channel])
                {
                    pedalUp = true;
                    release = ReleaseBytes;
                }
            }
            else if (command == 0xB0 && message[1] is 120 or 123)
            {
                resetNotes = true;
                var first = channel * 128;
                for (var key = first; key < first + 128; key++)
                {
                    resetNoteCount += _notes[key];
                }

                release = resetNoteCount * ReleaseBytes;
            }
        }

        if (!ring.TryWrite(MidiEventKind.Output, handle, timestamp.IsImmediate ? 0 : timestamp.Time.Ticks, message, reserve, release))
        {
            return SendResult.QueueFull;
        }

        if (noteOn)
        {
            _notes[note]++;
            _outstandingNotes++;
        }
        else if (noteOff)
        {
            _notes[note]--;
            _outstandingNotes--;
        }
        else if (resetNotes)
        {
            var first = channel * 128;
            for (var key = first; key < first + 128; key++)
            {
                _notes[key] = 0;
            }

            _outstandingNotes -= resetNoteCount;
        }

        if (pedalDown)
        {
            _pedals[channel] = true;
            _outstandingPedals++;
        }
        else if (pedalUp)
        {
            _pedals[channel] = false;
            _outstandingPedals--;
        }

        return SendResult.Sent;
    }

    /// <summary>Represents any accepted forwarded starts that no route release reached before endpoint reclamation.</summary>
    internal int ReleaseOutstanding(int maxMessages, out bool complete)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMessages);
        Span<byte> message = stackalloc byte[3];
        var sent = 0;
        if (_closed)
        {
            complete = _outstandingNotes == 0 && _outstandingPedals == 0;
            return 0;
        }

        var blocked = false;
        for (var channel = 0; channel < 16; channel++)
        {
            if (_pedals[channel])
            {
                if (sent == maxMessages)
                {
                    break;
                }

                message[0] = (byte)(0xB0 | channel);
                message[1] = 64;
                message[2] = 0;
                if (Send(message, MidiTimestamp.Immediate) != SendResult.Sent)
                {
                    blocked = true;
                    break;
                }

                sent++;
            }
        }

        for (var key = 0; !blocked && key < _notes.Length; key++)
        {
            var channel = key / 128;
            message[0] = (byte)(0x80 | channel);
            message[1] = (byte)(key % 128);
            message[2] = 0;
            while (_notes[key] > 0 && sent < maxMessages)
            {
                if (Send(message, MidiTimestamp.Immediate) != SendResult.Sent)
                {
                    blocked = true;
                    break;
                }

                sent++;
            }
        }

        complete = _outstandingNotes == 0 && _outstandingPedals == 0;

        return sent;
    }

    public void Dispose() => _closed = true;
}
