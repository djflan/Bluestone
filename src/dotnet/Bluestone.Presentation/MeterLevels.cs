using System.Diagnostics;
using Bluestone.Audio;

namespace Bluestone.Presentation;

/// <summary>How long a meter's clip indicator remains lit after the last over-level reading.</summary>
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
/// configured <see cref="ClipHold"/> after the last over-level reading, or until <see cref="ResetClip"/>. Updated in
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

    /// <summary>How long the clip indicator stays lit after the last reading over 0 dBFS.</summary>
    public ClipIndicatorHold ClipHold { get; set; } = ClipIndicatorHold.ThreeSeconds;

    /// <summary>Where <paramref name="decibels"/> falls on the scale: 0 at the floor, 1 at the ceiling.</summary>
    public static double Fraction(double decibels) => Math.Clamp((decibels - FloorDecibels) / (CeilingDecibels - FloorDecibels), 0, 1);

    /// <param name="reading">The engine's meter, or null when there is none (audio off): the meter falls to the floor.</param>
    /// <param name="timestamp">Now, in <see cref="Stopwatch"/> ticks.</param>
    public void Update(MeterReading? reading, long timestamp)
    {
        IsActive = reading is not null;
        var value = reading ?? default;
        PeakLeft = Decibels(value.PeakLeft);
        PeakRight = Decibels(value.PeakRight);
        RmsLeft = Decibels(value.RmsLeft);
        RmsRight = Decibels(value.RmsRight);
        if (value.PeakLeft > 1f || value.PeakRight > 1f)
        {
            Clipped = true;
            _lastClipAt = timestamp;
        }
        else if (Clipped && ClipHoldTicks() is { } clipHold && timestamp - _lastClipAt >= clipHold)
        {
            Clipped = false;
        }

        (HoldLeft, _heldLeftAt) = Hold(PeakLeft, HoldLeft, _heldLeftAt, timestamp);
        (HoldRight, _heldRightAt) = Hold(PeakRight, HoldRight, _heldRightAt, timestamp);
        Updated?.Invoke(this, EventArgs.Empty);
    }

    public void ResetClip()
    {
        if (!Clipped)
        {
            return;
        }

        Clipped = false;
        _lastClipAt = 0;
        Updated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Forgets everything shown so far: the meter is at the floor, with no peak held and no clip.</summary>
    public void Reset()
    {
        IsActive = false;
        PeakLeft = PeakRight = RmsLeft = RmsRight = HoldLeft = HoldRight = FloorDecibels;
        _heldLeftAt = _heldRightAt = 0;
        Clipped = false;
        _lastClipAt = 0;
        Updated?.Invoke(this, EventArgs.Empty);
    }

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
