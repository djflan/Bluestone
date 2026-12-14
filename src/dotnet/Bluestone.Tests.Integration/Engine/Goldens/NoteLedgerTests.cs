namespace Bluestone.Tests.Integration.Engine.Goldens;

/// <summary>The hanging-note check's ledger on hand-written MIDI: what it reports as still sounding.</summary>
public sealed class NoteLedgerTests
{
    [Fact]
    public void OverlappingNoteOns_NeedAsManyNoteOffs()
    {
        var ledger = Play([0x90, 60, 100], [0x90, 60, 90], [0x80, 60, 64]);
        Assert.Equal("ch1:60", ledger.Held());

        ledger.Apply(0x80, 60, 64);
        Assert.Equal("", ledger.Held());
    }

    [Fact]
    public void TwoUnreleasedNoteOns_AreCounted()
    {
        Assert.Equal("ch1:60x2", Play([0x90, 60, 100], [0x90, 60, 90]).Held());
    }

    [Fact]
    public void AVelocityZeroNoteOn_IsARelease()
    {
        Assert.Equal("", Play([0x92, 64, 100], [0x92, 64, 0]).Held());
    }

    [Fact]
    public void ANoteReleasedUnderThePedal_SoundsUntilPedalUp()
    {
        var ledger = Play([0x90, 60, 100], [0xB0, 64, 127], [0x80, 60, 64]);
        Assert.Equal("ch1:60(sustained) ch1:sustain", ledger.Held());

        ledger.Apply(0xB0, 64, 0);
        Assert.Equal("", ledger.Held());
    }

    [Fact]
    public void APedalLeftDown_IsReported_OnItsChannelOnly()
    {
        Assert.Equal("ch3:sustain", Play([0xB2, 64, 64], [0xB1, 64, 0]).Held());
    }

    [Theory]
    [InlineData(123)]
    [InlineData(120)]
    public void AllNotesOff_AndAllSoundOff_ClearTheirChannel(byte controller)
    {
        var ledger = Play([0x90, 60, 100], [0x90, 60, 100], [0x90, 64, 100], [0x91, 67, 100], [0xB0, controller, 0]);
        Assert.Equal("ch2:67", ledger.Held());
    }

    [Fact]
    public void AllNotesOff_ClearsSustainedNotes()
    {
        Assert.Equal("ch1:sustain", Play([0x90, 60, 100], [0xB0, 64, 127], [0x80, 60, 64], [0xB0, 123, 0]).Held());
    }

    [Fact]
    public void ResetAllControllers_ReleasesThePedal()
    {
        var ledger = Play([0x90, 60, 100], [0xB0, 64, 127], [0x80, 60, 64], [0x90, 62, 100], [0xB0, 121, 0]);
        Assert.Equal("ch1:62", ledger.Held());
    }

    private static GoldenTake.NoteLedger Play(params byte[][] messages)
    {
        var ledger = new GoldenTake.NoteLedger();
        foreach (var m in messages)
        {
            ledger.Apply(m[0], m[1], m[2]);
        }

        return ledger;
    }
}
