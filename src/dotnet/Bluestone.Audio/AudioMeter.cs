namespace Bluestone.Audio;

/// <summary>One meter reading: linear sample values (1 is full scale).</summary>
public readonly record struct MeterReading(float PeakLeft, float PeakRight, float RmsLeft, float RmsRight)
{
    /// <summary>Notes actually held at this junction by runtime publishers, independent of its audio level.</summary>
    public bool NotesHeld { get; init; }

    /// <summary>Whether this junction has an audio meter; note telemetry may be present without audio.</summary>
    public bool AudioAvailable { get; init; } = true;

    /// <summary>
    /// When the meter last measured a sample over full scale, in <see cref="System.Diagnostics.Stopwatch"/> ticks, or 0 if it
    /// has not since it was created or watched again. The held peak falls slowly and can stay over 1 long after the over;
    /// this marks each over block, so a reader lights a clip once per new value. Stopwatch ticks are one machine-wide,
    /// monotonic clock, so values stay ordered across graph rebuilds and an engine process restart.
    /// </summary>
    public long LastOverTimestamp { get; init; }

    public static double ToDecibels(float linear) => linear <= 0 ? double.NegativeInfinity : 20 * Math.Log10(linear);
}

/// <summary>
/// A stereo level meter, written by the audio thread and readable from any thread without locks.
/// Peak: the largest absolute sample, held and falling at <see cref="PeakFallDecibelsPerSecond"/>.
/// RMS: the root of an exponential average of squared samples with time constant <see cref="RmsTimeConstantSeconds"/>.
/// </summary>
public sealed class AudioMeter
{
    public const double PeakFallDecibelsPerSecond = 20;
    public const double RmsTimeConstantSeconds = 0.3;

    private int _peakLeft;
    private int _peakRight;
    private int _rmsLeft;
    private int _rmsRight;
    private float _heldLeft;
    private float _heldRight;
    private double _meanSquareLeft;
    private double _meanSquareRight;
    private volatile bool _watched = true;
    private volatile bool _restart;
    private long _lastOver;

    /// <summary>
    /// Whether the graph measures this meter. A strip's meter always is; a chain junction's only while a Device View shows
    /// it, so unwatched junctions cost nothing. Set from any thread; read on the audio thread. Watched again, the meter
    /// starts from silence: its held peak and average from before are not shown as if they were current.
    /// </summary>
    public bool IsWatched
    {
        get => _watched;
        set
        {
            if (value && !_watched)
            {
                _restart = true;
            }

            _watched = value;
        }
    }

    public MeterReading Read() => new(
        BitConverter.Int32BitsToSingle(Volatile.Read(ref _peakLeft)),
        BitConverter.Int32BitsToSingle(Volatile.Read(ref _peakRight)),
        BitConverter.Int32BitsToSingle(Volatile.Read(ref _rmsLeft)),
        BitConverter.Int32BitsToSingle(Volatile.Read(ref _rmsRight)))
    {
        LastOverTimestamp = Volatile.Read(ref _lastOver),
    };

    /// <summary>Audio thread only.</summary>
    internal void Update(StereoBuffer block, int sampleRate)
    {
        var frames = block.Frames;
        if (frames == 0)
        {
            return;
        }

        if (_restart)
        {
            _restart = false;
            _heldLeft = _heldRight = 0;
            _meanSquareLeft = _meanSquareRight = 0;
            Volatile.Write(ref _lastOver, 0);
        }

        var fall = (float)Math.Pow(10, -PeakFallDecibelsPerSecond * frames / sampleRate / 20);
        var alpha = 1 - Math.Exp(-1 / (RmsTimeConstantSeconds * sampleRate));
        var peakLeft = Peak(block.Left);
        var peakRight = Peak(block.Right);
        _heldLeft = Math.Max(peakLeft, _heldLeft * fall);
        _heldRight = Math.Max(peakRight, _heldRight * fall);
        if (peakLeft > 1f || peakRight > 1f)
        {
            MarkOver(ref _lastOver);
        }

        _meanSquareLeft = MeanSquare(block.Left, _meanSquareLeft, alpha);
        _meanSquareRight = MeanSquare(block.Right, _meanSquareRight, alpha);
        Volatile.Write(ref _peakLeft, BitConverter.SingleToInt32Bits(_heldLeft));
        Volatile.Write(ref _peakRight, BitConverter.SingleToInt32Bits(_heldRight));
        Volatile.Write(ref _rmsLeft, BitConverter.SingleToInt32Bits((float)Math.Sqrt(_meanSquareLeft)));
        Volatile.Write(ref _rmsRight, BitConverter.SingleToInt32Bits((float)Math.Sqrt(_meanSquareRight)));
    }

    /// <summary>
    /// Audio thread only. Records an over block: now, in Stopwatch ticks (a lock-free, allocation-free clock read), and
    /// always later than the over before so a reader can tell consecutive over blocks apart.
    /// </summary>
    internal static void MarkOver(ref long lastOver)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var previous = Volatile.Read(ref lastOver);
        Volatile.Write(ref lastOver, now > previous ? now : previous + 1);
    }

    private static float Peak(ReadOnlySpan<float> samples)
    {
        var peak = 0f;
        foreach (var sample in samples)
        {
            peak = Math.Max(peak, Math.Abs(sample));
        }

        return peak;
    }

    private static double MeanSquare(ReadOnlySpan<float> samples, double meanSquare, double alpha)
    {
        foreach (var sample in samples)
        {
            meanSquare += ((double)sample * sample - meanSquare) * alpha;
        }

        // Flush denormals so a silent channel settles at exactly zero.
        return meanSquare < 1e-20 ? 0 : meanSquare;
    }
}
