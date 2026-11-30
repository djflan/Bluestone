namespace Bluestone.Presentation;

/// <summary>The console meter's shared dB taper. Positions remain normalized fractions in saved gradients.</summary>
public static class ConsoleMeterScale
{
    private static readonly (double Db, double Fraction)[] Taper =
    [
        (-60, 0), (-48, 0.12), (-36, 0.25), (-24, 0.40), (-12, 0.60), (-6, 0.72), (0, 0.86), (6, 1),
    ];

    /// <summary>The dB value and normalized fraction at each taper knot, from the meter floor to its ceiling.</summary>
    public static IReadOnlyList<(double Db, double Fraction)> Knots { get; } = Array.AsReadOnly(Taper);

    /// <summary>The lowest dB value represented by this scale.</summary>
    public const double MinimumDb = -60;

    /// <summary>The highest dB value represented by this scale.</summary>
    public const double MaximumDb = 6;

    /// <summary>Maps a dB value to its normalized meter position, clamped to [0, 1].</summary>
    public static double Position(double db)
    {
        if (double.IsNaN(db) || db <= Taper[0].Db)
        {
            return 0;
        }

        for (var i = 1; i < Taper.Length; i++)
        {
            if (db <= Taper[i].Db)
            {
                var (d0, f0) = Taper[i - 1];
                var (d1, f1) = Taper[i];
                return f0 + ((db - d0) / (d1 - d0) * (f1 - f0));
            }
        }

        return 1;
    }

    /// <summary>Maps a normalized meter position to dB, clamped to this scale's floor and ceiling.</summary>
    public static double Db(double fraction)
    {
        if (fraction <= 0)
        {
            return Taper[0].Db;
        }

        for (var i = 1; i < Taper.Length; i++)
        {
            if (fraction <= Taper[i].Fraction)
            {
                var (d0, f0) = Taper[i - 1];
                var (d1, f1) = Taper[i];
                return d0 + ((fraction - f0) / (f1 - f0) * (d1 - d0));
            }
        }

        return Taper[^1].Db;
    }
}
