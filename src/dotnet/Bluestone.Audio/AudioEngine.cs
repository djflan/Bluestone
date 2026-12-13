using System.Diagnostics;
using Bluestone.Audio.Devices;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins;

namespace Bluestone.Audio;

/// <summary>
/// Renders the current <see cref="AudioGraph"/> for an audio device (as its <see cref="IAudioRenderer"/>) or for the
/// <see cref="OfflineAudioDriver"/>. Control threads publish graphs and transport changes; the audio thread picks them
/// up between blocks without waiting. The graph always renders blocks of exactly <see cref="BlockFrames"/> (plugins
/// need one block size throughout); device callbacks of another size are served from the last rendered block, which
/// adds less than one block of latency when the device's buffer is not a multiple of the block size.
/// </summary>
public sealed class AudioEngine : IAudioRenderer, IDisposable
{
    internal PluginReleaseQueue? PluginReleases { get; init; }

    // AudioHost is the sole producer. The device callback is the sole consumer while the stream runs.
    // A close joins the callback before transferring that role; a callback advances only one release step.
    internal sealed class PluginReleaseQueue
    {
        private Entry _head = new(null, default);
        private Entry _tail;
        private Entry? _waiting;
        private Entry? _lastWaiting;

        public PluginReleaseQueue() => _tail = _head;

        public void Add(PluginNode.Retirement job, RenderFence readers)
        {
            var next = new Entry(job, readers);
            Volatile.Write(ref _tail.Next, next);
            _tail = next;
        }

        public void Advance()
        {
            if (Volatile.Read(ref _head.Next) is { } incoming)
            {
                _head = incoming;
                AppendWaiting(incoming);
            }

            if (_waiting is not { } next)
            {
                return;
            }

            _waiting = next.WaitingNext;
            if (_waiting is null)
            {
                _lastWaiting = null;
            }

            next.WaitingNext = null;
            var release = next.Job!;
            if (next.Readers.IsComplete)
            {
                CollectBudget.Begin(Stopwatch.GetTimestamp());
                try
                {
                    release.Advance();
                }
                finally
                {
                    CollectBudget.End();
                }
            }

            if (release.IsComplete)
            {
                next.Job = null;
                next.Readers = default;
            }
            else
            {
                AppendWaiting(next);
            }
        }

        private void AppendWaiting(Entry entry)
        {
            if (_lastWaiting is { } tail)
            {
                tail.WaitingNext = entry;
            }
            else
            {
                _waiting = entry;
            }

            _lastWaiting = entry;
        }

        private sealed class Entry(PluginNode.Retirement? job, RenderFence readers)
        {
            public PluginNode.Retirement? Job = job;
            public RenderFence Readers = readers;
            public Entry? Next;
            public Entry? WaitingNext;
        }
    }

    private readonly float[] _master;
    private readonly float[] _tone;
    private readonly AudioClickRenderer? _audioClick;
    private int _pending;
    private readonly DiskStreamer? _streamer;
    private readonly HashSet<IStreamedSource> _serviced = [];
    private AudioGraph _graph;
    private readonly bool _trackRetirements;
    private long _blocksStarted;
    private long _blocksCompleted;
    private ToneNode? _testTone;
    private double _collectShare;

    /// <param name="sampleRate">The device's rate in Hz; graphs and sources are built for it.</param>
    /// <param name="blockFrames">The largest block nodes see (plugin instances must accept this many frames).</param>
    /// <param name="streamFromDisk">Start the disk-streamer thread. Off for deterministic tests, which call <see cref="ServiceStreams"/>.</param>
    /// <param name="audioClick">The transport's lock-free metronome source, or null.</param>
    /// <param name="trackRetirements">Track block completion for an external owner of retired graphs.</param>
    public AudioEngine(int sampleRate, int blockFrames = 256, bool streamFromDisk = true, IAudioClickSource? audioClick = null, bool trackRetirements = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1000);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockFrames);
        SampleRate = sampleRate;
        BlockFrames = blockFrames;
        _master = new float[2 * blockFrames];
        _tone = new float[2 * blockFrames];
        _audioClick = audioClick is null ? null : new AudioClickRenderer(audioClick);
        _trackRetirements = trackRetirements;
        _graph = AudioGraph.Silent(blockFrames);
        _graph.PrepareMeters(sampleRate);
        _streamer = streamFromDisk ? new DiskStreamer(this) : null;
    }

    public int SampleRate { get; }

    public int BlockFrames { get; }

    public AudioTransport Transport { get; } = new();

    public AudioEngineStatistics Statistics { get; } = new();

    /// <summary>The graph being rendered.</summary>
    public AudioGraph Graph => Volatile.Read(ref _graph);

    /// <summary>
    /// The share of each block's period that plugin collects in it may wait for, all together (<see cref="CollectBudget"/>),
    /// or 0 for no shared bound (each plugin waits its own collect wait). The engine process sets it, so a late worker can
    /// never hold the device callback past it (ADR 0044 step 7). Any thread; it applies from the next block.
    /// </summary>
    public double CollectBudgetShare
    {
        get => Volatile.Read(ref _collectShare);
        set => Volatile.Write(ref _collectShare, Math.Clamp(value, 0, 1));
    }

    /// <summary>A test tone added after the master (null for none). Any thread.</summary>
    public ToneNode? TestTone
    {
        get => Volatile.Read(ref _testTone);
        set => Volatile.Write(ref _testTone, value);
    }

    /// <summary>
    /// Prepares and swaps in a new graph; the audio thread uses it from its next block. Call from a control thread,
    /// never from the audio render callback.
    /// </summary>
    public void Publish(AudioGraph graph)
    {
        PreparePublication(graph);
        CommitPublication(graph);
        WakeDiskReader();
    }

    /// <summary>Prepares graph-independent render resources before a validated publication.</summary>
    public void PreparePublication(AudioGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (graph.BlockFrames != BlockFrames)
        {
            throw new ArgumentException($"The graph was built for {graph.BlockFrames}-frame blocks; this engine renders {BlockFrames}.", nameof(graph));
        }

        graph.PrepareMeters(SampleRate);
        graph.PreparePluginBindingsFrom(Volatile.Read(ref _graph));
    }

    /// <summary>Publishes a prepared graph. A renderer already in a block keeps its old graph.</summary>
    public void CommitPublication(AudioGraph graph)
    {
        if (!graph.IsPreparedFrom(Volatile.Read(ref _graph)))
        {
            throw new InvalidOperationException("The graph was prepared against a superseded predecessor.");
        }

        Volatile.Write(ref _graph, graph);
    }

    internal bool IsPreparedPublicationCurrent(AudioGraph graph) => graph.IsPreparedFrom(Volatile.Read(ref _graph));

    /// <summary>Notifies the optional disk reader after publication, outside the publishing transaction.</summary>
    public void WakeDiskReader() => _streamer?.Wake();

    /// <summary>After publication, fences all renders that might have read its predecessor.</summary>
    public RenderFence RetireReaders() =>
        _trackRetirements ? new(this, Interlocked.Read(ref _blocksStarted)) : throw new InvalidOperationException("The engine is not tracking retired graph readers.");

    public readonly struct RenderFence
    {
        private readonly AudioEngine _engine;
        private readonly long _block;

        internal RenderFence(AudioEngine engine, long block)
        {
            _engine = engine;
            _block = block;
        }

        public bool IsComplete => _engine is null || Volatile.Read(ref _engine._blocksCompleted) >= _block;
    }

    /// <summary>Reads ahead for every disk source of the current graph, on the calling thread. For tests without the streamer thread.</summary>
    public void ServiceStreams()
    {
        if (_streamer is not null)
        {
            throw new InvalidOperationException("The disk streamer thread services this engine.");
        }

        DiskStreamer.ServiceOnce(Graph, _serviced);
    }

    public void Render(Span<float> interleaved, int frames, int channels, in AudioDeviceBlock block)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            RenderBlocks(interleaved, frames, channels, block);
        }
#pragma warning disable CA1031 // The audio thread must never unwind; the callback becomes silence and is counted.
        catch (Exception)
#pragma warning restore CA1031
        {
            interleaved.Clear();
            Statistics.Fault();
        }

        Statistics.Record(Stopwatch.GetTimestamp() - started, frames, SampleRate, block.Discontinuity);
    }

    /// <summary>Stops the disk streamer and closes the files of the disk sources of the last graph it served.</summary>
    public void Dispose()
    {
        _streamer?.Dispose();
        foreach (var source in _serviced)
        {
            source.Close();
        }

        _serviced.Clear();
    }

    private void RenderBlocks(Span<float> interleaved, int frames, int channels, in AudioDeviceBlock block)
    {
        var done = 0;
        while (done < frames)
        {
            if (_pending == 0)
            {
                // This block's first frame is heard after what this callback has already filled. The graph's latency is
                // rendered ahead of the transport, so what the master puts out is what the transport plays then.
                var heard = block.HeardTimestamp + (done * Stopwatch.Frequency / SampleRate);
                var blockId = _trackRetirements ? Interlocked.Increment(ref _blocksStarted) : 0;
                try
                {
                    var graph = Volatile.Read(ref _graph);
                    Transport.BeginBlock(heard, SampleRate, graph.LatencyFrames);
                    RenderBlock(graph, heard);
                }
                finally
                {
                    if (blockId != 0)
                    {
                        Volatile.Write(ref _blocksCompleted, blockId);
                    }
                }

                _pending = BlockFrames;
            }

            var count = Math.Min(frames - done, _pending);
            var from = BlockFrames - _pending;
            var master = new StereoBuffer(_master.AsSpan(from, count), _master.AsSpan(BlockFrames + from, count));
            Interleave(master, interleaved.Slice(done * channels, count * channels), channels);
            _pending -= count;
            done += count;
        }
    }

    private void RenderBlock(AudioGraph graph, long heard)
    {
        PluginReleases?.Advance();
        var context = Transport.Next(BlockFrames, SampleRate) with { HeardTimestamp = heard };
        var master = StereoBuffer.Of(_master, BlockFrames, BlockFrames);
        var share = Volatile.Read(ref _collectShare);
        if (share > 0)
        {
            CollectBudget.Begin(Stopwatch.GetTimestamp() + (long)(share * BlockFrames * Stopwatch.Frequency / SampleRate));
        }

        try
        {
            graph.Render(context, master, _audioClick);
        }
        finally
        {
            if (share > 0)
            {
                CollectBudget.End();
            }
        }
        if (Volatile.Read(ref _testTone) is { } tone)
        {
            var toneBlock = StereoBuffer.Of(_tone, BlockFrames, BlockFrames);
            toneBlock.Clear();
            tone.Render(context, toneBlock, toneBlock);
            master.Add(toneBlock);
        }

        Transport.Advance(context);
    }

    private static void Interleave(StereoBuffer source, Span<float> destination, int channels)
    {
        var frames = source.Frames;
        if (channels == 1)
        {
            for (var i = 0; i < frames; i++)
            {
                destination[i] = 0.5f * (source.Left[i] + source.Right[i]);
            }

            return;
        }

        destination.Clear();
        for (var i = 0; i < frames; i++)
        {
            destination[i * channels] = source.Left[i];
            destination[(i * channels) + 1] = source.Right[i];
        }
    }
}
