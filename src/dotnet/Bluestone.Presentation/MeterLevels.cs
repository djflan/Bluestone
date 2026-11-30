using System.Diagnostics;
using Bluestone.Audio;

namespace Bluestone.Presentation;

/// <summary>How long a meter's clip indicator remains lit after the last over, measured from the over itself.</summary>
public enum ClipIndicatorHold
{
    /// <summary>One second.</summary>
    OneSecond,

    /// <summary>Two seconds.</summary>
    TwoSeconds,

    /// <summary>Three seconds.</summary>
    ThreeSeconds,

    /// <summary>Keep the indicator lit until it is explicitly cleared.</summary>
    UntilCleared,
}

/// <summary>
/// What a level meter shows, in dBFS: the engine's falling peak and its RMS per side, a peak hold that stays at the
/// highest peak for <see cref="HoldTime"/> before following the peak down, and a clip light that stays on for the
/// configured <see cref="ClipHold"/> after the last over, or until <see cref="ResetClip"/>. The light follows the meter's
/// over events (<see cref="MeterReading.LastOverTimestamp"/>), not its slowly falling held peak, so each over lights it
/// once: a reset or an expired hold stays dark until the next over. Updated in
/// place on the UI thread, with no allocation, so a meter view can redraw from it about 30 times a second.
/// </summary>
public sealed class MeterLevels
{
    /// <summary>The bottom of the scale; anything quieter shows as this.</summary>
    public const double FloorDecibels = -60;

    /// <summary>The top of the scale.</summary>
    public const double CeilingDecibels = 6;

    public static readonly TimeSpan HoldTime = TimeSpan.FromSeconds(2);

    private long _heldLeftAt;
    private long _heldRightAt;
    private long _lastClipAt;
    private long _seenOver;
    private long _resetAt;

    /// <summary>Raised after every <see cref="Update"/> or <see cref="Reset"/>, and when <see cref="ResetClip"/> clears a latched clip.</summary>
    public event EventHandler? Updated;

    /// <summary>A reading arrived (audio is running and the strip is in the engine's graph).</summary>
    public bool IsActive { get; private set; }

    public double PeakLeft { get; private set; } = FloorDecibels;

    public double PeakRight { get; private set; } = FloorDecibels;

    public double RmsLeft { get; private set; } = FloorDecibels;

    public double RmsRight { get; private set; } = FloorDecibels;

    public double HoldLeft { get; private set; } = FloorDecibels;

    public double HoldRight { get; private set; } = FloorDecibels;

    /// <summary>Whether the clip indicator is still lit after an over-level reading or until <see cref="ResetClip"/>.</summary>
    public bool Clipped { get; private set; }

    /// <summary>How long the clip indicator stays lit after the last over 0 dBFS, measured from the over itself.</summary>
    public ClipIndicatorHold ClipHold { get; set; } = ClipIndicatorHold.ThreeSeconds;

    /// <summary>Where <paramref name="decibels"/> falls on the scale: 0 at the floor, 1 at the ceiling.</summary>
    public static double Fraction(double decibels) => Math.Clamp((decibels - FloorDecibels) / (CeilingDecibels - FloorDecibels), 0, 1);

    /// <param name="reading">The engine's meter, or null when there is none (audio off): the meter falls to the floor.</param>
    /// <param name="timestamp">
    /// Now, in <see cref="Stopwatch"/> ticks: the clock of <see cref="MeterReading.LastOverTimestamp"/>, which the clip
    /// hold is measured from.
    /// </param>
    public void Update(MeterReading? reading, long timestamp)
    {
        IsActive = reading is not null;
        var value = reading ?? default;
        PeakLeft = Decibels(value.PeakLeft);
        PeakRight = Decibels(value.PeakRight);
        RmsLeft = Decibels(value.RmsLeft);
        RmsRight = Decibels(value.RmsRight);

        // A new over is one later than any shown here, and no older than the last reset or clear. The
        // hold runs from the over itself, on the same machine-wide clock, so a late report or a paused UI adds nothing:
        // an over whose hold has already ended when it is seen does not light at all.
        if (value.LastOverTimestamp > _seenOver && value.LastOverTimestamp > _resetAt)
        {
            _seenOver = value.LastOverTimestamp;
            if (!Expired(value.LastOverTimestamp, timestamp))
            {
                Clipped = true;
                _lastClipAt = value.LastOverTimestamp;
            }
        }

        if (Clipped && Expired(_lastClipAt, timestamp))
        {
            Clipped = false;
        }

        (HoldLeft, _heldLeftAt) = Hold(PeakLeft, HoldLeft, _heldLeftAt, timestamp);
        (HoldRight, _heldRightAt) = Hold(PeakRight, HoldRight, _heldRightAt, timestamp);
        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Clears the clip light. Every over up to now counts as cleared, lit or not: one that happened before this but is
    /// reported after it (a late status, a meter not yet polled) does not light the lamp again; only a later over does.
    /// </summary>
    public void ResetClip()
    {
        _resetAt = Stopwatch.GetTimestamp();
        if (!Clipped)
        {
            return;
        }

        Clipped = false;
        _lastClipAt = 0;
        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Forgets everything shown so far: the meter is at the floor, with no peak held and no clip. An over from before
    /// the reset (a source's over this meter never showed) does not light the clip; only one from now on does.
    /// </summary>
    public void Reset()
    {
        IsActive = false;
        PeakLeft = PeakRight = RmsLeft = RmsRight = HoldLeft = HoldRight = FloorDecibels;
        _heldLeftAt = _heldRightAt = 0;
        Clipped = false;
        _lastClipAt = 0;
        _resetAt = Stopwatch.GetTimestamp();
        Updated?.Invoke(this, EventArgs.Empty);
    }

    private bool Expired(long overAt, long timestamp) => ClipHoldTicks() is { } clipHold && timestamp - overAt >= clipHold;

    private long? ClipHoldTicks() => ClipHold switch
    {
        ClipIndicatorHold.OneSecond => Stopwatch.Frequency,
        ClipIndicatorHold.TwoSeconds => 2 * Stopwatch.Frequency,
        ClipIndicatorHold.ThreeSeconds => 3 * Stopwatch.Frequency,
        _ => null,
    };

    private static (double Hold, long At) Hold(double peak, double hold, long heldAt, long timestamp) =>
        peak >= hold || Stopwatch.GetElapsedTime(heldAt, timestamp) >= HoldTime ? (peak, timestamp) : (hold, heldAt);

    private static double Decibels(float linear) => Math.Max(FloorDecibels, MeterReading.ToDecibels(linear));
}
