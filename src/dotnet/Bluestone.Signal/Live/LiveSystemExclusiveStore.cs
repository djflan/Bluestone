namespace Bluestone.Signal.Live;

/// <summary>
/// Fixed room for the system exclusive messages of one route's block (ADR 0056): a <see cref="LiveEvent"/> of kind
/// <see cref="LiveEventKind.SystemExclusive"/> points into it, so carrying one through a route allocates nothing. The route
/// calls <see cref="BeginBlock"/> before each block; a message is valid until then. One real-time thread at a time.
/// </summary>
public sealed class LiveSystemExclusiveStore
{
    private readonly byte[] _bytes;
    private int _used;

    /// <param name="capacity">Bytes one block holds.</param>
    public LiveSystemExclusiveStore(int capacity = 8 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _bytes = new byte[capacity];
    }

    /// <summary>Messages that did not fit in a block, since the store was created.</summary>
    public long Dropped { get; private set; }

    /// <summary>Frees every message of the block before.</summary>
    public void BeginBlock() => _used = 0;

    /// <summary>A system exclusive event at <paramref name="tick"/> holding a copy of <paramref name="message"/>; false when the block's room is spent.</summary>
    public bool TryAdd(long tick, ReadOnlySpan<byte> message, out LiveEvent e)
    {
        if (message.Length > _bytes.Length - _used)
        {
            Dropped++;
            e = default;
            return false;
        }

        message.CopyTo(_bytes.AsSpan(_used));
        e = new LiveEvent(tick, LiveEventKind.SystemExclusive, 0, 0, 0) { Payload = _bytes.AsMemory(_used, message.Length) };
        _used += message.Length;
        return true;
    }
}
