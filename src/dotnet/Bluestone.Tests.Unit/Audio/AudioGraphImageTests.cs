using Bluestone.Application.Audio;
using Bluestone.Audio;
using Bluestone.Audio.Clips;
using Bluestone.Audio.Plugins;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Mixing;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Signal;
using CsCheck;

namespace Bluestone.Tests.Unit.Audio;

/// <summary>
/// The project's audio graph described as plain data, written as an image, read back, and realized elsewhere (ADR 0044)
/// must render exactly what the graph built in one place renders, and a damaged image must be refused.
/// </summary>
public sealed class AudioGraphImageTests : IDisposable
{
    private const int Rate = 48_000;
    private const int Block = 256;
    private static readonly Ppqn Resolution = new(480);
    private readonly string _directory = TestAudioFiles.Directory();

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void AGraphRealizedFromItsImage_RendersExactlyWhatTheProjectsGraphRenders()
    {
        var project = RichProject();
        var signal = SignalGraph.Evaluate(project, DeviceCatalog.BuiltIn);

        using var direct = new ProjectAudioGraph(Rate, Block, _ => null);
        var built = direct.Build(project, signal, DeviceCatalog.BuiltIn, _directory);
        var expected = Render(built.Graph, Rate * 3);

        using var describing = new ProjectAudioGraph(Rate, Block, _ => null);
        var (description, problems) = describing.Describe(project, signal, DeviceCatalog.BuiltIn, _directory);
        using var realizer = new AudioGraphRealizer(Rate, Block, _ => null);
        var realized = realizer.Realize(AudioGraphImage.Read(AudioGraphImage.ToArray(description)));
        var actual = Render(realized.Graph, Rate * 3);

        Assert.Empty(built.Problems);
        Assert.Empty(problems);
        Assert.Empty(realized.Problems);
        Assert.Equal(built.Graph.LatencyFrames, realized.Graph.LatencyFrames);
        Assert.Contains(expected, s => s != 0f);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ADescription_RoundTrips_WithPluginSchedulesAndEveryKindOfStep()
    {
        var description = RichDescription();

        var image = AudioGraphImage.ToArray(description);
        var read = AudioGraphImage.Read(image);

        Assert.Equal(AudioGraphImage.Version, BitConverter.ToInt32(image, 4));
        AssertSame(description, read);
        Assert.Equal(image, AudioGraphImage.ToArray(read));
        Assert.Equal(image.Length, AudioGraphImage.Measure(description));
    }

    [Fact]
    public void AnEmptyDescription_RoundTrips()
    {
        var read = AudioGraphImage.Read(AudioGraphImage.ToArray(AudioGraphDescription.Empty));

        AssertSame(AudioGraphDescription.Empty, read);
    }

    [Fact]
    public void Write_RefusesADestinationThatIsTooSmall()
    {
        var description = RichDescription();

        Assert.Throws<ArgumentException>(() => AudioGraphImage.Write(description, new byte[AudioGraphImage.Measure(description) - 1]));
    }

    [Fact]
    public void DamagedOrForeignImages_AreRefused()
    {
        var image = AudioGraphImage.ToArray(RichDescription());

        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(image.AsSpan(0, 100)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(With(image, 0, 0)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithInt(image, 4, AudioGraphImage.Version + 1)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(image.AsSpan(0, image.Length - 8)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithDouble(image, 136, double.NaN)));

        // A node claiming more events or regions than its section holds is refused before anything is sized by the
        // claim (this once ran out of memory). A node entry is 84 bytes: key, kind, name, first region, region count,
        // first event, event count, parameters, plugin link, gain, and event-device settings. The first node is the
        // plugin, the second the clips.
        var nodes = BitConverter.ToInt32(image, 12);
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithInt(image, nodes + 36, int.MaxValue)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithInt(image, nodes + 84 + 28, int.MaxValue)));

        // A plugin link that is missing, on a clips node, or out of range is refused too. A link entry is 56 bytes:
        // collect wait, path, generation, the exchange's shape (six ints), pipeline depth, latency, and bypass.
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithInt(image, nodes + 48, 7)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithInt(image, nodes + 84 + 48, 0)));
        var links = BitConverter.ToInt32(image, 4 + (4 * 20));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithInt(image, links + 40, 3)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithInt(image, links + 16, 0)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithInt(image, links + 48, 2)));
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(WithLong(image, links, -1)));

        // An exchange the engine would open must be named by its full path.
        var relative = new AudioGraphDescriptionBuilder();
        relative.AddNode(new DescribedNode(DescribedNodeKind.Plugin, Guid.NewGuid(), "Synth")
        {
            Link = new DescribedPluginLink(new ExchangeOptions(256, 0, 2), 2, TimeSpan.Zero, false, 0, new PluginDataPlane("instance.bsx", 1, new ExchangeOptions(256, 0, 2))),
        });
        Assert.Throws<InvalidDataException>(() => AudioGraphImage.Read(AudioGraphImage.ToArray(relative.Build(0, []))));
    }

    [Fact]
    public void EventDeviceNodesAndEventWires_RoundTrip()
    {
        var builder = new AudioGraphDescriptionBuilder();
        var source = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, Guid.NewGuid(), "Source"));
        var transpose = builder.AddNode(new DescribedNode(DescribedNodeKind.EventDevice, Guid.NewGuid(), "Transpose")
        {
            Events = new DescribedEventDevice("bluestone.transpose", 0, 960) { Parameters = [new DescribedParameterValue(1, 71)] },
        });
        var map = builder.AddNode(new DescribedNode(DescribedNodeKind.EventDevice, Guid.NewGuid(), "Channel mapping")
        {
            Events = new DescribedEventDevice(string.Empty, 0, 960) { Map = [.. Enumerable.Range(0, 16).Select(c => c == 0 ? 3 : -1)] },
        });
        var silent = builder.AddNode(new DescribedNode(DescribedNodeKind.EventDevice, Guid.NewGuid(), "Missing effect")
        {
            Events = new DescribedEventDevice(string.Empty, 15, 960),
        });
        var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, Guid.NewGuid(), "Synth"));
        builder.WireEvents(source, transpose);
        builder.WireEvents(transpose, map);
        builder.WireEvents(map, silent);
        builder.WireEvents(silent, instrument);
        builder.ConnectToMaster(instrument);
        var description = builder.Build(0, []);

        var read = AudioGraphImage.Read(AudioGraphImage.ToArray(description));

        Assert.Equal(description.Steps, read.Steps);
        for (var i = 0; i < description.Nodes.Length; i++)
        {
            Assert.Equal(description.Nodes[i].Kind, read.Nodes[i].Kind);
            Assert.True(description.Nodes[i].Events?.IsSameAs(read.Nodes[i].Events) ?? read.Nodes[i].Events is null);
        }

        Assert.Throws<ArgumentException>(() => builder.WireEvents(instrument, instrument));

        // A payload the engine could not run is refused when read, never thrown while realizing.
        Assert.Throws<ArgumentException>(() => builder.AddNode(new DescribedNode(DescribedNodeKind.EventDevice, Guid.NewGuid(), "Fine")
        {
            Events = new DescribedEventDevice("bluestone.transpose", 0, short.MaxValue + 1),
        }));
        Assert.Throws<ArgumentException>(() => builder.AddNode(new DescribedNode(DescribedNodeKind.EventDevice, Guid.NewGuid(), "Nothing")
        {
            Events = new DescribedEventDevice(string.Empty, 0, 960),
        }));
    }

    [Fact]
    public void TrackLiveInputNodeAndItsEventWire_RoundTrip()
    {
        var track = Guid.NewGuid();
        var builder = new AudioGraphDescriptionBuilder();
        var source = builder.AddNode(new DescribedNode(DescribedNodeKind.LiveInput, track, "Keyboard track"));
        var instrument = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, Guid.NewGuid(), "Synth"));
        builder.WireEvents(source, instrument);

        var description = builder.Build(0, []);
        var image = AudioGraphImage.ToArray(description);
        var decoded = AudioGraphImage.Read(image);

        Assert.Equal(AudioGraphImage.Version, BitConverter.ToInt32(image, 4));
        Assert.Equal(description.Nodes, decoded.Nodes);
        Assert.Equal(description.Steps, decoded.Steps);
    }

    [Fact]
    public void AnyCorruptedByte_IsEitherReadOrRefused_NeverAnotherFailure()
    {
        var image = AudioGraphImage.ToArray(RichDescription());
        Gen.Select(Gen.Int[0, image.Length - 1], Gen.Byte).Sample((at, value) =>
        {
            try
            {
                _ = AudioGraphImage.Read(With(image, at, value));
            }
            catch (InvalidDataException)
            {
            }
        }, iter: 5_000);
    }

    // A trimmed clip with gain and equal-power fades routes through a Group, and a looping clip has a pre-fader send
    // to an Effect return; one more track is muted.
    private Project RichProject()
    {
        var tone = TestAudioFiles.Sine(Rate, 1, 440, Rate, amplitude: 0.5);
        var other = TestAudioFiles.Sine(Rate, 1, 660, Rate / 2, amplitude: 0.4);
        TestAudioFiles.Wave(_directory, "tone.wav", "float32", Rate, 1, tone);
        TestAudioFiles.Wave(_directory, "other.wav", "pcm24", Rate, 1, other);
        var faded = new AudioClip(ClipId.New(), new Tick(240), new TickSpan(720), new TickSpan(120), new AudioSource("tone.wav", Rate, Rate, 1))
        {
            GainDecibels = -3,
            FadeIn = new TickSpan(120),
            FadeOut = new TickSpan(240),
            FadeShape = FadeShape.EqualPower,
        };
        var looped = new AudioClip(ClipId.New(), new Tick(0), new TickSpan(1_920), TickSpan.Zero, new AudioSource("other.wav", Rate / 2, Rate, 1))
        {
            Loop = new ClipLoop(new Tick(0), new TickSpan(300)),
        };
        var bus = Track.Create("Bus", TrackRole.Group)
            .WithAudioStrip(new AudioStrip { GainDecibels = -2, Pan = 0.25 });
        var reverb = Track.Create("Return", TrackRole.Effect)
            .WithAudioStrip(new AudioStrip { GainDecibels = -6 });
        var vocal = Track.Create("Vocal", TrackRole.Audio).WithClip(faded).WithGroup(bus.Id)
            .WithAudioStrip(new AudioStrip { Pan = -0.5 });
        var pad = Track.Create("Pad", TrackRole.Audio).WithClip(looped)
            .WithAudioStrip(new AudioStrip { GainDecibels = -40 });
        var silent = Track.Create("Muted", TrackRole.Audio).WithClip(faded with { Id = ClipId.New() }).WithMuted(true)
            .WithAudioStrip(AudioStrip.Default);
        return Project.CreateNew() with
        {
            Sequence = Sequence.CreateEmpty(Resolution).WithTrack(vocal).WithTrack(pad).WithTrack(silent).WithTrack(bus).WithTrack(reverb),
            MasterStrip = new AudioStrip { GainDecibels = -1 },
            Connections =
            [
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(vocal.Id), SignalNode.Track(bus.Id)),
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(bus.Id), SignalNode.Master),
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(pad.Id), SignalNode.Master),
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(pad.Id), SignalNode.Track(reverb.Id)) with
                {
                    AudioPurpose = AudioRoutePurpose.Send,
                    SendLevelDecibels = -3,
                    SendPreFader = true,
                },
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(reverb.Id), SignalNode.Master),
                SignalConnection.Create(SignalKind.Audio, SignalNode.Track(silent.Id), SignalNode.Master),
            ],
        };
    }

    // Every kind of node and step, a plugin schedule with notes, a pitch bend, SysEx, and parameter changes, a looped
    // clip, and settings that differ from the defaults.
    // Fixed keys, so the image, and so a failing corruption seed, is the same on every run.
    private static AudioGraphDescription RichDescription()
    {
        var key = 0;
        Guid Key() => new($"00000000-0000-0000-0000-{++key:000000000000}");
        var builder = new AudioGraphDescriptionBuilder();
        var channel = builder.AddStrip(new DescribedStrip(Key(), new MixerStripSettings(-6, 0.5, Muted: false, Soloed: true))
        {
            GainAutomation = [new DescribedAutomationPoint(0, -6, true), new DescribedAutomationPoint(24_000, 3, false)],
            PanAutomation = [new DescribedAutomationPoint(0, -1, true), new DescribedAutomationPoint(24_000, 1, false)],
        });
        var bus = builder.AddStrip(new DescribedStrip(Key(), new MixerStripSettings(-1.5, -0.25, Muted: true)));
        var send = builder.AddStrip(new DescribedStrip(Key(), default));
        builder.RouteStrip(channel, bus);
        builder.SendStrip(channel, send, -12, preFader: true);
        builder.SendStrip(bus, send, -3.5, preFader: false);
        PluginEvent.TryCreateSystemExclusive(0, [0xF0, 0x43, 0x10, 0x4C, 0x00, 0x00, 0x7E, 0x00, 0xF7], out var reset);
        var schedule = new PluginSchedule(
            [
                new(0, reset),
                new(100, PluginEvent.NoteOn(0, 0, 60, 100)),
                new(200, PluginEvent.PitchBend(0, 0, 10_000)),
                new(300, PluginEvent.NoteOff(0, 0, 60, 64)),
                new(300, PluginEvent.ControlChange(0, 3, 74, 90)),
                new(400, PluginEvent.ProgramChange(0, 15, 12)),
            ],
            [new(50, 7, 0.25), new(450, 7, 0.75)]);
        var synth = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, Key(), "Sÿnth ♪")
        {
            Schedule = schedule,
            Link = new DescribedPluginLink(new ExchangeOptions(256, 0, 2, 2, 256, 128), 2, TimeSpan.FromMilliseconds(2), false, 256, new PluginDataPlane("/data/bluestone-plugins/instance-7.bsx", 3, new ExchangeOptions(256, 0, 2, 2, 256, 128))),
        });
        var clips = builder.AddNode(new DescribedNode(DescribedNodeKind.Clips, Key(), "Drums")
        {
            Regions =
            [
                new AudioClipRegion("/audio/drums.wav", 1_000, 96_000, 0.5) { Envelope = new AudioClipEnvelope(0.5f, 480, 960, EqualPower: true) },
                new AudioClipRegion("/audio/drums.wav", 100_000, 200_000, 0) { LoopStartSeconds = 0.25, LoopLengthSeconds = 1.5 },
            ],
        });
        var effect = builder.AddNode(new DescribedNode(DescribedNodeKind.Plugin, Key(), "Verb")
        {
            Link = new DescribedPluginLink(new ExchangeOptions(128, 2, 2, 3, 64, 32, sidechainChannels: 2), 3, TimeSpan.FromMilliseconds(1.5), true, 1024, null),
        });
        builder.Monitor(synth);
        builder.Connect(synth, effect);
        builder.Connect(clips, effect);
        builder.ConnectToStrip(effect, channel);
        builder.ConnectToMaster(clips);
        var gain = builder.AddNode(new DescribedNode(DescribedNodeKind.Gain, Key(), "Receiver") { Gain = 0.5f });
        builder.Connect(clips, gain);
        builder.ConnectSidechain(synth, effect);
        builder.ConnectEvents(synth, effect, 256);
        builder.ConnectToMaster(gain);
        builder.AddMeterPoint(Key(), []);
        builder.AddMeterPoint(Key(), [synth, clips]);
        builder.AddMeterPoint(Key(), [effect]);
        builder.AddMasterBusMeterPoint(Key());
        return builder.Build(
            -2.5,
            [Key(), Key()],
            masterPan: 0.25,
            masterMuted: true,
            masterGainAutomation: [new DescribedAutomationPoint(0, -12, true), new DescribedAutomationPoint(24_000, 0, false)],
            masterPanAutomation: [new DescribedAutomationPoint(0, 1, true), new DescribedAutomationPoint(24_000, -1, false)]);
    }

    private static void AssertSame(AudioGraphDescription expected, AudioGraphDescription actual)
    {
        Assert.Equal(expected.MasterGainDecibels, actual.MasterGainDecibels);
        Assert.Equal(expected.MasterPan, actual.MasterPan);
        Assert.Equal(expected.MasterMuted, actual.MasterMuted);
        Assert.Equal(expected.MasterGainAutomation.ToArray(), actual.MasterGainAutomation.ToArray());
        Assert.Equal(expected.MasterPanAutomation.ToArray(), actual.MasterPanAutomation.ToArray());
        Assert.Equal(expected.Strips.Length, actual.Strips.Length);
        foreach (var (e, a) in expected.Strips.Zip(actual.Strips))
        {
            Assert.Equal((e.Key, e.Settings), (a.Key, a.Settings));
            Assert.Equal(e.GainAutomation.ToArray(), a.GainAutomation.ToArray());
            Assert.Equal(e.PanAutomation.ToArray(), a.PanAutomation.ToArray());
        }
        Assert.Equal(expected.Steps, actual.Steps);
        Assert.Equal(
            expected.MeterPoints.Select(p => (p.Key, string.Join(",", p.Nodes), p.IncludesMasterBus)),
            actual.MeterPoints.Select(p => (p.Key, string.Join(",", p.Nodes), p.IncludesMasterBus)));
        Assert.True(expected.Retained.SetEquals(actual.Retained));
        Assert.Equal(expected.Nodes.Length, actual.Nodes.Length);
        foreach (var (e, a) in expected.Nodes.Zip(actual.Nodes))
        {
            Assert.Equal((e.Kind, e.Key, e.Name), (a.Kind, a.Key, a.Name));
            Assert.Equal(e.Regions, a.Regions);
            Assert.Equal(e.Link, a.Link);
            Assert.Equal(e.Gain, a.Gain);
            Assert.True(e.Schedule.HasSameContent(a.Schedule), $"{e.Name}'s schedule differs.");
        }
    }

    private static float[] Render(AudioGraph graph, int frames)
    {
        using var engine = new AudioEngine(Rate, Block, streamFromDisk: false);
        engine.Publish(graph);
        engine.Transport.Play(0);
        return new OfflineAudioDriver(engine).Render(frames, Block);
    }

    private static byte[] With(byte[] image, int at, byte value)
    {
        var copy = (byte[])image.Clone();
        copy[at] = value;
        return copy;
    }

    private static byte[] WithInt(byte[] image, int at, int value)
    {
        var copy = (byte[])image.Clone();
        BitConverter.TryWriteBytes(copy.AsSpan(at), value);
        return copy;
    }

    private static byte[] WithLong(byte[] image, int at, long value)
    {
        var copy = (byte[])image.Clone();
        BitConverter.TryWriteBytes(copy.AsSpan(at), value);
        return copy;
    }

    private static byte[] WithDouble(byte[] image, int at, double value)
    {
        var copy = (byte[])image.Clone();
        BitConverter.TryWriteBytes(copy.AsSpan(at), value);
        return copy;
    }
}
