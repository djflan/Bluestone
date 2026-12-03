using Bluestone.Application.Audio;
using Bluestone.Application.Engine;
using Bluestone.Application.Plugins;
using Bluestone.Benchmarks;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using Bluestone.Engine.Protocol;
using Bluestone.Plugins.Protocol;

namespace Bluestone.Tests.Unit.Benchmarks;

public sealed class EngineProbesTests
{
    private static readonly PluginIdentity Sine = new("bluestone-reference", "bluestone.reference", "reference.sine", "Reference Sine", "Bluestone", PluginKind.Instrument, "1.0.0");
    private static readonly AudioStreamInfo Stream = new(48_000, 2, 128, 0, null, 0) { DeviceBufferFrames = 128 };
    private static readonly IEngineLink Link = new TestLink();

    [Fact]
    public void LiveProject_UsesAnAudioCapableSynthAndValidGroupOutput()
    {
        var (project, synthId) = EngineProbes.AudioProject.BuildProject(Project.CreateNew(), string.Empty, clips: 0, notes: false);
        var definition = PluginDeviceHost.DefinitionOf(Sine);
        var synth = project.Sequence.FindTrack(synthId)!;
        var group = Assert.Single(project.Sequence.Tracks, t => t.Role == TrackRole.Group);

        Assert.NotNull(synth.AudioStrip);
        Assert.Equal(group.Id, synth.Group);
        Assert.Equal(definition.Id, Assert.Single(project.ChainOf(synthId)!.Devices).Definition.Id);
        Assert.Contains(project.Connections, c => c.Source == SignalNode.Track(synthId) && c.Destination == SignalNode.Track(group.Id));
        Assert.Contains(project.Connections, c => c.Source == SignalNode.Track(group.Id) && c.Destination == SignalNode.Master);
        Assert.Empty(SignalRoutingValidator.Errors(SignalRoutingValidator.Validate(project, id => id == definition.Id ? definition : BuiltInDevices.Find(id))));
    }

    [Fact]
    public void LiveEvidence_LatchesFallbackAndDoesNotRecoverOnLaterGoodStatus()
    {
        var evidence = new EngineProbes.AudioProject.LiveEvidence();
        evidence.Arm(Stream);
        evidence.BeginMeasurement();
        evidence.Received(Link, Device(AudioDeviceState.Running));
        evidence.Received(Link, Status(0, 0.25f));
        Assert.Equal((true, 1, 0.25f, (string?)null, 0), evidence.Snapshot());

        evidence.Received(Link, Device(AudioDeviceState.Fallback));
        evidence.Received(Link, Device(AudioDeviceState.Running));
        evidence.BeginMeasurement();
        evidence.Received(Link, Status(0, 0.1f));

        var result = evidence.Snapshot();
        Assert.False(result.Valid);
        Assert.Contains("Fallback", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void LiveEvidence_LatchesGraphLatency()
    {
        var latency = new EngineProbes.AudioProject.LiveEvidence();
        latency.Arm(Stream);
        latency.Received(Link, Status(128, 0));
        Assert.False(latency.Snapshot().Valid);
    }

    [Fact]
    public void LiveEvidence_RejectsStreamChangesAndEngineDisconnectEvenAfterRecovery()
    {
        var changed = new EngineProbes.AudioProject.LiveEvidence();
        changed.Arm(Stream);
        changed.Received(Link, Device(AudioDeviceState.Running) with { DeviceBufferFrames = 256 });
        changed.Received(Link, Device(AudioDeviceState.Running));
        Assert.False(changed.Snapshot().Valid);

        var disconnected = new EngineProbes.AudioProject.LiveEvidence();
        disconnected.Arm(Stream);
        disconnected.Disconnected(Link);
        disconnected.Connected(Link, restarted: true);
        disconnected.Received(Link, Status(0, 0));
        Assert.False(disconnected.Snapshot().Valid);
    }

    [Fact]
    public void LiveEvidence_AudioStatusReportsGraphLatencyNotPluginDepth()
    {
        var evidence = new EngineProbes.AudioProject.LiveEvidence();
        evidence.Arm(Stream);
        evidence.BeginMeasurement();
        evidence.Received(Link, Status(0, 0.25f));

        // AudioStatus carries graph latency, not the plugin's actual pipeline depth.
        Assert.True(evidence.Snapshot().Valid);
        Assert.Equal(1, evidence.Snapshot().Statuses);
    }

    [Fact]
    public void LiveEvidence_IgnoresAudioMessagesReceivedBeforeArming()
    {
        var evidence = new EngineProbes.AudioProject.LiveEvidence();
        evidence.Received(Link, new EngineProblem(-1, "device unavailable", EngineProblemArea.Audio));
        evidence.Received(Link, Device(AudioDeviceState.Fallback));
        evidence.Arm(Stream);

        var result = evidence.Snapshot();

        Assert.True(result.Valid);
        Assert.Equal(0, result.AudioProblems);
    }

    [Fact]
    public void LiveEvidence_ReportsAudioProblemsWithoutAbortingRepeatableMeasurement()
    {
        var evidence = new EngineProbes.AudioProject.LiveEvidence();
        evidence.Arm(Stream);
        evidence.BeginMeasurement();
        evidence.Received(Link, new EngineProblem(-1, "reference instrument missed a live deadline", EngineProblemArea.Audio));

        var result = evidence.Snapshot();

        Assert.True(result.Valid);
        Assert.Equal(1, result.AudioProblems);
        Assert.Contains("missed a live deadline", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(480, 128, 10.0, 6_000L)]
    [InlineData(480, 0, 10.0, 6_000L)]
    [InlineData(128, 128, 2.6667, 22_500L)]
    public void DevicePeriod_JudgesTheNegotiatedBufferNotTheRequest(int negotiated, int requested, double periodMs, long callbacks)
    {
        var stream = new AudioStreamInfo(48_000, 2, requested, 0, null, 0) { DeviceBufferFrames = negotiated };

        var (period, expected) = EngineProbes.DevicePeriod(stream, seconds: 60);

        Assert.Equal(periodMs, period!.Value, 3);
        Assert.Equal(callbacks, expected);
    }

    [Fact]
    public void DevicePeriod_HasNoTargetWhenTheDeviceDoesNotReportItsBuffer()
    {
        var stream = new AudioStreamInfo(48_000, 2, 128, 0, null, 0) { DeviceBufferFrames = 0 };

        Assert.Equal((null, null), EngineProbes.DevicePeriod(stream, seconds: 60));
    }

    [Theory]
    [InlineData(0, "automatic")]
    [InlineData(128, "128")]
    public void Requested_LabelsAutomaticAndExplicitBufferSizes(int frames, string label) =>
        Assert.Equal(label, EngineProbes.Requested(frames));

    [Theory]
    [InlineData(3, 4, 8, 1, 4)]
    [InlineData(3, 8, 8, 5, 0)]
    public void SplitWithdrawn_SeparatesStartupAndSteadyCounters(long before, long boundary, long after, long startup, long steady)
    {
        Assert.Equal((startup, steady), PluginPipelineProbe.SplitWithdrawn(before, boundary, after));
    }

    private static AudioDeviceStatus Device(AudioDeviceState state) => new(1, state, null, 48_000, 2, 128, 0, null, 128);

    private static AudioStatus Status(int latency, float peak) =>
        new(new MeterSpec(peak, peak, 0, 0), [], new AudioCounters(1, 0, 0, 0, 0, 0, 0, 0, 0, latency));

    private sealed class TestLink : IEngineLink
    {
        public bool Send(EngineMessage message) => true;
    }
}
