using Bluestone.Audio;
using Bluestone.Presentation;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The console's shared vertical geometry and dB taper: the gain-LED gutter, the fader travel, the meter, and its scale
/// all place a dB value with the same curve, so 0 dB on the scale sits level with the fader cap at unity and with the
/// gain LEDs lit to unity. The curve gives the working range (−24 to +6 dB) most of the travel, as on a console fader.
/// </summary>
internal static class ConsoleRail
{
    /// <summary>The fader travel starts this far below the top of the fader zone (room for the cap's top half).</summary>
    public const double TravelTop = 12;

    /// <summary>The fader travel ends this far above the bottom of the fader zone.</summary>
    public const double TravelBottomInset = 6;

    /// <summary>The meter sits this far inside the fader zone, top and bottom.</summary>
    public const double MeterInset = 4;

    /// <summary>Where <paramref name="db"/> sits on the Peak scale (−60 to +6 dB), from 0 at the floor to 1 at the top.</summary>
    public static double Position(double db) => ConsoleMeterScale.Position(db);

    /// <summary>The dB value at <paramref name="fraction"/> of the Peak scale; the inverse of <see cref="Position"/>.</summary>
    public static double Db(double fraction) => ConsoleMeterScale.Db(fraction);

    /// <summary>
    /// Where a meter reading in a display mode's unit sits on that mode's scale: the Peak modes use the console taper, the
    /// others (VU, K, LUFS) are linear over their own range.
    /// </summary>
    public static double Fraction(MixerMeterMode mode, double value)
    {
        if (double.IsNaN(value))
        {
            return 0;
        }

        if (mode == MixerMeterMode.PeakRms)
        {
            return Position(value);
        }

        var (floor, ceiling) = MixerRail.Range(mode);
        return MixerRail.Fraction(value, floor, ceiling);
    }

    /// <summary>The y of <paramref name="fraction"/> of a travel from <paramref name="bottom"/> up to <paramref name="top"/>.</summary>
    public static double Y(double top, double bottom, double fraction) => bottom - (Math.Clamp(fraction, 0, 1) * (bottom - top));
}
