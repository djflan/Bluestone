using Bluestone.Application.Live;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Time;
using Bluestone.Midi.Endpoints;
using Bluestone.Signal;
using Bluestone.Tests.Unit.Playback;

namespace Bluestone.Tests.Unit.Application;

/// <summary>
/// A live route the live thread pumps to an output (ADR 0056): each pumped block frees the system exclusive room of the
/// block before, as an audio block does, and its plugin stages follow the song's position while it plays.
/// </summary>
public sealed class LivePumpedRouteTests
{
    private const int Rate = 48_000;

    [Fact]
    public void EachPumpedBlock_FreesTheSystemExclusiveRoomOfTheBlockBefore()
    {
        var context = new LiveContext(Project.CreateNew(), DeviceCatalog.BuiltIn, new Dictionary<EndpointId, IMidiOutput>(), _ => null, null, null!);
        var runner = LiveRunner.Create(new LiveRoutePlan(default, [], LiveTargetKind.External, null, null), context, new LiveLatencyMeter());
        var message = new byte[1024];
        message[0] = 0xF0;
        message[^1] = 0xF7;
        while (runner.SystemExclusive.TryAdd(0, message, out _))
        {
        }

        runner.Pump(TimeSpan.FromSeconds(1), 120);
        runner.Pump(TimeSpan.FromSeconds(1.01), 120);

        // Without the reset the route's 8 KB would stay spent, and every later message would be dropped.
        Assert.True(runner.SystemExclusive.TryAdd(0, message, out _));
    }

    [Fact]
    public void APumpedPluginStage_FollowsTheSongWhilePlaying_AndCountsItsOwnFramesWhenStopped()
    {
        using var fixture = new PlaybackFixture();
        fixture.Load(PlaybackFixture.Note(0, 10));
        fixture.Engine.Play(new Tick(1000));
        fixture.PumpAt(0);

        // At 500 PPQN and 120 BPM a tick is a millisecond: 250 ms after the start the song is at 1.25 s.
        var playing = LiveRunner.TransportAt(fixture.Engine, PlaybackFixture.Start + TimeSpan.FromMilliseconds(250), 120, Rate, freeFrame: 77);
        Assert.Equal((60_000L, true), (playing.SamplePosition, playing.IsPlaying));

        fixture.Engine.Stop();
        fixture.PumpAt(400);
        var stopped = LiveRunner.TransportAt(fixture.Engine, PlaybackFixture.Start + TimeSpan.FromMilliseconds(400), 120, Rate, freeFrame: 77);
        Assert.Equal((77L, false), (stopped.SamplePosition, stopped.IsPlaying));
        Assert.Equal(77, LiveRunner.TransportAt(null, TimeSpan.Zero, 120, Rate, 77).SamplePosition);
    }
}
