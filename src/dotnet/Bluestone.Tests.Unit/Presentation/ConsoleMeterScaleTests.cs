using Bluestone.Presentation;

namespace Bluestone.Tests.Unit.Presentation;

public sealed class ConsoleMeterScaleTests
{
    [Fact]
    public void PositionAndDb_UseEveryConsoleTaperKnot()
    {
        (double Db, double Fraction)[] expected =
        [
            (-60, 0), (-48, 0.12), (-36, 0.25), (-24, 0.40), (-12, 0.60), (-6, 0.72), (0, 0.86), (6, 1),
        ];

        Assert.Equal(expected, ConsoleMeterScale.Knots);
        foreach (var (db, fraction) in expected)
        {
            Assert.Equal(fraction, ConsoleMeterScale.Position(db));
            Assert.Equal(db, ConsoleMeterScale.Db(fraction));
        }
    }

    [Fact]
    public void PositionAndDb_AreInverseBetweenKnots_AndClampAtTheEnds()
    {
        foreach (var db in new[] { -57.25, -42, -30, -18.5, -9, -3, 2.75 })
        {
            Assert.Equal(db, ConsoleMeterScale.Db(ConsoleMeterScale.Position(db)), precision: 12);
        }

        Assert.Equal(0, ConsoleMeterScale.Position(double.NaN));
        Assert.Equal(0, ConsoleMeterScale.Position(-61));
        Assert.Equal(1, ConsoleMeterScale.Position(7));
        Assert.Equal(ConsoleMeterScale.MinimumDb, ConsoleMeterScale.Db(-0.1));
        Assert.Equal(ConsoleMeterScale.MaximumDb, ConsoleMeterScale.Db(1.1));
    }

    [Theory]
    [InlineData(-8.25, "-8.3 dB")]
    [InlineData(-8.24, "-8.2 dB")]
    [InlineData(0, "0 dB")]
    public void FormatDb_RoundsToOneDecimal(double db, string expected) =>
        Assert.Equal(expected, GradientEditorViewModel.FormatDb(db));
}
