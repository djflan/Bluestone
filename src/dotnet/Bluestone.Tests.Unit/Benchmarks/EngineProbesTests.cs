using System.Diagnostics;
using Bluestone.Application.Audio;
using Bluestone.Application.Engine;
using Bluestone.Application.Plugins;
using Bluestone.Audio.Devices;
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
    private const int ProbeSampleRate = 48_000;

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

    [Fact]
    public void LiveP999Metrics_ReportsTotalAddedAndExactSampleCount()
    {
        var metrics = EngineProbes.LiveP999Metrics(
            (TimeSpan.FromMilliseconds(8), 3),
            outputLatencyMs: 4,
            periodMs: 2.5,
            actualBuffer: 128);

        Assert.Equal("live.total.p999", metrics.Total.Name);
        Assert.Equal(8, metrics.Total.Value);
        Assert.Equal("live.added.p999", metrics.Added.Name);
        Assert.Equal(1.5, metrics.Added.Value);
        Assert.Equal(Targets.LiveAddedMs, metrics.Added.Target);
        Assert.Equal("live.p999.samples", metrics.Samples.Name);
        Assert.Equal("samples", metrics.Samples.Unit);
        Assert.Equal(3, metrics.Samples.Value);
    }

    [Fact]
    public void WarmLiveP999Samples_WarmsForwardedInputWhenNoSamplesExist()
    {
        var reads = 0;
        var warmUps = 0;

        var result = EngineProbes.WarmLiveP999Samples(
            () => ++reads == 1 ? (null, 0) : (TimeSpan.FromMilliseconds(7), 1),
            () => warmUps++,
            TimeSpan.FromSeconds(1));

        Assert.Equal((TimeSpan.FromMilliseconds(7), 1), result);
        Assert.Equal(1, warmUps);
    }

    [Fact]
    public void LiveP999Metrics_AcceptsSingleSampleNearestRankWindow()
    {
        var metrics = EngineProbes.LiveP999Metrics(
            (TimeSpan.FromMilliseconds(6), 1),
            outputLatencyMs: 4,
            periodMs: 2.5,
            actualBuffer: 128);

        Assert.Equal(6, metrics.Total.Value);
        Assert.Equal(-0.5, metrics.Added.Value);
        Assert.Equal(1, metrics.Samples.Value);
    }

    [Fact]
    public void LiveP999Metrics_RejectsAnEmptyOrUnavailableWindow()
    {
        Assert.Throws<ArgumentException>(() => EngineProbes.LiveP999Metrics(
            (null, 0),
            outputLatencyMs: 4,
            periodMs: 2.5,
            actualBuffer: 128));
        Assert.Throws<ArgumentException>(() => EngineProbes.LiveP999Metrics(
            (null, 1),
            outputLatencyMs: 4,
            periodMs: 2.5,
            actualBuffer: 128));
    }

    [Fact]
    public void LoopbackPairing_ComparesCapturedOnsetsWithExactModeledTimestamps()
    {
        var pairing = EngineProbes.PairLoopbackOnsets(
            [new LiveModelSample(700, 1_000), new LiveModelSample(1_700, 3_000)],
            [1_010, 2_990],
            toleranceTicks: 100);

        Assert.Equal(0, pairing.UnmatchedModeled);
        Assert.Equal(0, pairing.UnmatchedCaptured);
        Assert.Equal([10L, -10L], pairing.Matches.Select(match => match.CapturedTimestamp - match.ModeledHeardTimestamp));
    }

    [Fact]
    public void LoopbackPairing_UsesEachOnsetOnlyOnceAndCountsUnmatchedEvents()
    {
        var oneToOne = EngineProbes.PairLoopbackOnsets(
            [new LiveModelSample(1, 1_000)],
            [999, 1_002],
            toleranceTicks: 100);

        Assert.Single(oneToOne.Matches);
        Assert.Equal(1, oneToOne.UnmatchedCaptured);
        Assert.Equal(0, oneToOne.UnmatchedModeled);

        var unmatched = EngineProbes.PairLoopbackOnsets(
            [new LiveModelSample(1, 1_000), new LiveModelSample(2, 2_000)],
            [1_005, 8_000],
            toleranceTicks: 10);
        Assert.Single(unmatched.Matches);
        Assert.Equal(1, unmatched.UnmatchedModeled);
        Assert.Equal(1, unmatched.UnmatchedCaptured);
    }

    [Fact]
    public void LoopbackPairing_AnEmptyMeasurementIsNotASuccessShapedDistribution()
    {
        var pairing = EngineProbes.PairLoopbackOnsets([], [], toleranceTicks: 100);
        var metric = EngineProbes.LoopbackModelErrorMetric([]);

        Assert.Empty(pairing.Matches);
        Assert.Equal(0, pairing.UnmatchedModeled);
        Assert.Equal(0, pairing.UnmatchedCaptured);
        Assert.False(metric.Pass);
        Assert.Contains("<no samples>", metric.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void LoopbackModelErrorMetric_RejectsNegativeTailBeyondAbsoluteTarget()
    {
        var metric = EngineProbes.LoopbackModelErrorMetric([-0.6, 0.2]);

        Assert.Equal(0.6, metric.Distribution!.Max);
        Assert.False(metric.Pass);
    }

    [Fact]
    public void BoundedOnsets_TracksOneOnsetForASustainedSineAndRearmsAfterSilence()
    {
        var onsets = new EngineProbes.BoundedOnsets(capacity: 4);
        const int frames = 128;
        var framePosition = 0;

        void Capture(bool audible)
        {
            var samples = new float[frames * 2];
            if (audible)
            {
                for (var i = 0; i < frames; i++)
                {
                    var sample = 0.5f * MathF.Sin(2 * MathF.PI * 440 * (framePosition + i) / ProbeSampleRate);
                    samples[i * 2] = sample;
                    samples[(i * 2) + 1] = sample;
                }
            }

            var timestamp = (long)((double)framePosition * Stopwatch.Frequency / ProbeSampleRate);
            var block = new AudioCaptureBlock(framePosition, timestamp, TimeSpan.Zero, ProbeSampleRate);
            onsets.Capture(samples, frames, 2, block);
            framePosition += frames;
        }

        for (var i = 0; i < 8; i++)
        {
            Capture(audible: true);
        }

        Assert.Single(onsets.Snapshot().Timestamps);

        for (var i = 0; i < 3; i++)
        {
            Capture(audible: false);
        }

        Capture(audible: true);

        Assert.Equal(2, onsets.Snapshot().Timestamps.Length);
        Assert.Equal(0, onsets.Overflow);
    }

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
