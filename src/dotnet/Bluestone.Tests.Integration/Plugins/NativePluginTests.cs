using System.Collections.Immutable;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Protocol.Exchange;
using Bluestone.Plugins.Scanning;
using static Bluestone.Tests.Integration.Plugins.PluginTestHost;

namespace Bluestone.Tests.Integration.Plugins;

/// <summary>
/// VST3 and CLAP through the native plugin host, with Bluestone's Rust test plugins (built and packaged with these tests,
/// so they run on every CI runner): scanning, loading, processing with sample-accurate parameters and events, state,
/// rendering a MIDI effect offline, and a killed worker that is restarted from its state.
/// </summary>
[Collection(PluginProcessTests.Name)]
public sealed class NativePluginTests
{
    private const int Frames = 64;

    public static TheoryData<string> Formats() => new() { "vst3", "clap" };

    public static string ModulePath(string format) =>
        Path.Combine(AppContext.BaseDirectory, "test-plugins", $"BluestoneTestPlugins.{format}");

    /// <summary>Scans the format's test module in a scanner process and returns its plugins by name.</summary>
    internal static async Task<Dictionary<string, PluginIdentity>> ScanAsync(PluginTestHost host, string format)
    {
        using var scanner = new PluginScanner(new PluginScannerOptions(Path.Combine(host.Directory, "scan")));
        var result = await scanner.RescanAsync(ModulePath(format), ignoreQuarantine: true, Ct);
        Assert.True(result.Failure is null, $"Scanning {ModulePath(format)} failed: {result.Failure}");
        return result.Plugins.ToDictionary(p => p.DisplayName);
    }

    public static PluginInstanceRequest Request(PluginIdentity plugin, string format, int inputs, int outputs, int frames = Frames) =>
        new(plugin, 48_000, frames, inputs, outputs) { ModulePath = ModulePath(format) };

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Scanning_TheTestModule_FindsItsPlugins_WithTheirKinds(string format)
    {
        await using var host = new PluginTestHost();

        var plugins = await ScanAsync(host, format);

        Assert.Equal(PluginKind.AudioEffect, plugins["Test Gain"].Kind);
        Assert.Equal(PluginKind.Instrument, plugins["Test Sine"].Kind);
        Assert.Equal(PluginKind.MidiEffect, plugins["Test Transpose"].Kind);
        Assert.Equal(PluginKind.AudioEffect, plugins["Test Key"].Kind);
        Assert.Equal(PluginKind.Instrument, plugins["Test Echo"].Kind);
        Assert.Equal(PluginKind.AudioEffect, plugins["Test Trigger"].Kind);
        Assert.Equal(PluginKind.Instrument, plugins["Test Carrier"].Kind);
        Assert.All(plugins.Values, p => Assert.Equal(format, p.Format));
        Assert.All(plugins.Values, p => Assert.Equal("BluestoneTestPlugins", p.ModuleId));
        Assert.All(plugins.Values, p => Assert.Equal("Bluestone", p.Vendor));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task ASidechain_ReachesThePluginsAuxiliaryBus_AndAPluginWithoutOneReportsNone(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var key = await host.CreateRunningAsync(Request(plugins["Test Key"], format, 2, 2) with { SidechainChannels = 2 });
        var gain = await host.CreateRunningAsync(Request(plugins["Test Gain"], format, 2, 2) with { SidechainChannels = 2 });

        Assert.Equal(2, key.PluginSidechainChannels);
        Assert.Equal(0, gain.PluginSidechainChannels);

        // Test Key at its default mix puts out exactly its sidechain, and not its main input.
        var input = new float[2 * Frames];
        var sidechain = new float[2 * Frames];
        var output = new float[2 * Frames];
        var events = new PluginEvent[16];
        Array.Fill(input, 0.25f);
        Array.Fill(sidechain, 0.75f);
        var position = 0L;
        BlockOutcome Process()
        {
            var outcome = key.ProcessBlock(Frames, input, output, default, events, new TransportState(position, 120, true), sidechain);
            position += Frames;
            return outcome;
        }

        Assert.Equal(ProcessOutcome.Priming, Process().Outcome);
        Assert.Equal(ProcessOutcome.Processed, Process().Outcome);
        Assert.All(output, s => Assert.Equal(0.75f, s));

        // Without a sidechain this block, the plugin's aux bus hears silence.
        var silent = key.ProcessBlock(Frames, input, output, default, events, new TransportState(position, 120, true));
        Assert.Equal(ProcessOutcome.Processed, silent.Outcome);
        Assert.Equal(ProcessOutcome.Processed, key.ProcessBlock(Frames, input, output, default, events, new TransportState(position + Frames, 120, true)).Outcome);
        Assert.All(output, s => Assert.Equal(0f, s));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task EachPlugin_ReportsWhetherItDeclaresAnEventOutput(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);

        async Task<bool> ProducesEvents(string name, int inputs, int outputs) =>
            (await host.CreateRunningAsync(Request(plugins[name], format, inputs, outputs))).PluginProducesEvents;

        Assert.True(await ProducesEvents("Test Echo", 0, 2), "an instrument with an event output");
        Assert.True(await ProducesEvents("Test Trigger", 2, 2), "an audio effect with an event output");
        Assert.True(await ProducesEvents("Test Transpose", 0, 0), "a MIDI effect");
        Assert.False(await ProducesEvents("Test Sine", 0, 2), "an instrument without an event output");
        Assert.False(await ProducesEvents("Test Carrier", 0, 2), "an instrument with an audio input and no event output");
        Assert.False(await ProducesEvents("Test Gain", 2, 2), "an audio effect without an event output");
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task AnInstrumentWithAnEventOutput_PutsOutItsOwnNotes(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var echo = await host.CreateRunningAsync(Request(plugins["Test Echo"], format, 0, 2));
        var driver = new BlockDriver(echo, Frames);

        driver.Process([PluginEvent.NoteOn(0, 2, 60, 100), PluginEvent.NoteOff(10, 2, 60)]);
        driver.Process();

        Assert.Equal(ProcessOutcome.Processed, driver.LastOutcome.Outcome);
        Assert.Equal([PluginEvent.NoteOn(0, 2, 72, 100), PluginEvent.NoteOff(10, 2, 72)], driver.OutputEvents.ToArray());
        Assert.Contains(driver.Output, s => s != 0f);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task AnAudioEffectWithAnEventOutput_TurnsItsInputIntoNotes_AndPassesTheAudio(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var trigger = await host.CreateRunningAsync(Request(plugins["Test Trigger"], format, 2, 2));
        var driver = new BlockDriver(trigger, Frames);
        foreach (var channel in new[] { 0, 1 })
        {
            driver.Input.AsSpan((channel * Frames) + 20, 20).Fill(0.8f);
        }

        Assert.Equal(ProcessOutcome.Priming, driver.Process().Outcome);
        Assert.Equal(ProcessOutcome.Processed, driver.Process().Outcome);

        Assert.Equal([PluginEvent.NoteOn(20, 0, 60, 100), PluginEvent.NoteOff(40, 0, 60)], driver.OutputEvents.ToArray());
        Assert.Equal(driver.Input, driver.Output);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task AnInstrumentWithAnAudioInput_HearsTheSidechain_AndOneWithoutReportsNone(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var carrier = await host.CreateRunningAsync(Request(plugins["Test Carrier"], format, 0, 2) with { SidechainChannels = 2 });
        var sine = await host.CreateRunningAsync(Request(plugins["Test Sine"], format, 0, 2) with { SidechainChannels = 2 });

        Assert.Equal(2, carrier.PluginSidechainChannels);
        Assert.Equal(0, sine.PluginSidechainChannels);

        // Test Carrier puts out its (only) audio input bus, which the host feeds from the sidechain.
        var sidechain = new float[2 * Frames];
        var output = new float[2 * Frames];
        var events = new PluginEvent[16];
        sidechain.AsSpan(0, Frames).Fill(0.75f);
        sidechain.AsSpan(Frames).Fill(-0.5f);
        var position = 0L;
        BlockOutcome Process(float[]? side)
        {
            var outcome = carrier.ProcessBlock(Frames, default, output, default, events, new TransportState(position, 120, true), side);
            position += Frames;
            return outcome;
        }

        Assert.Equal(ProcessOutcome.Priming, Process(sidechain).Outcome);
        Assert.Equal(ProcessOutcome.Processed, Process(sidechain).Outcome);
        Assert.All(output.AsSpan(0, Frames).ToArray(), s => Assert.Equal(0.75f, s));
        Assert.All(output.AsSpan(Frames).ToArray(), s => Assert.Equal(-0.5f, s));

        // Without a sidechain, the instrument's input bus hears silence.
        Assert.Equal(ProcessOutcome.Processed, Process(null).Outcome);
        Assert.Equal(ProcessOutcome.Processed, Process(null).Outcome);
        Assert.All(output, s => Assert.Equal(0f, s));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Gain_ReportsItsParameters_ScalesAudio_AndAMidBlockChangeLandsOnTheExactSample(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var gain = await host.CreateRunningAsync(Request(plugins["Test Gain"], format, 2, 2));

        Assert.Equal(["Gain", "Invert"], gain.Parameters.Select(p => p.Name));
        Assert.Equal(0.5, gain.Parameters[0].DefaultValue, 6);
        Assert.Equal(1, gain.Parameters[1].StepCount);
        Assert.All(gain.Parameters, p => Assert.True(p.IsUserFacing));

        var driver = new BlockDriver(gain, Frames);
        Array.Fill(driver.Input, 1.0f);
        Assert.Equal(ProcessOutcome.Priming, driver.Process().Outcome);
        Assert.True(gain.QueueParameterChange(0, 0.25, sampleOffset: 37));
        Assert.Equal(ProcessOutcome.Processed, driver.Process().Outcome);
        Assert.All(driver.Output, s => Assert.Equal(1.0f, s));
        Assert.Equal(ProcessOutcome.Processed, driver.Process().Outcome);
        foreach (var channel in new[] { 0, 1 })
        {
            var block = driver.Channel(channel);
            Assert.All(block[..37], s => Assert.Equal(1.0f, s));
            Assert.All(block[37..], s => Assert.Equal(0.5f, s));
        }

        var values = await gain.GetParametersAsync(Ct);
        Assert.Equal(0.25, values.Single(v => v.Id == 0).Value, 6);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Sine_PlaysANoteAtItsPitch_OnBothChannels(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var sine = await host.CreateRunningAsync(Request(plugins["Test Sine"], format, 0, 2, frames: 256));
        var driver = new BlockDriver(sine, 256);
        var left = new List<float>();

        driver.Process([PluginEvent.NoteOn(0, 0, 69, 127)]);
        for (var b = 0; b < 40; b++)
        {
            Assert.Equal(ProcessOutcome.Processed, driver.Process().Outcome);
            Assert.Equal(driver.Channel(0), driver.Channel(1));
            left.AddRange(driver.Channel(0));
        }

        var crossings = 0;
        for (var i = 4800; i < 9600; i++)
        {
            if (left[i - 1] < 0 && left[i] >= 0)
            {
                crossings++;
            }
        }

        Assert.InRange(crossings, 43, 45);
        Assert.InRange(left.Max(), 0.249f, 0.251f);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task SettingAParameter_WhileBlocksStream_LeavesTheAudioUndisturbed(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var plain = await host.CreateRunningAsync(Request(plugins["Test Sine"], format, 0, 2, frames: 256));
        var edited = await host.CreateRunningAsync(Request(plugins["Test Sine"], format, 0, 2, frames: 256));
        var plainDriver = new BlockDriver(plain, 256);
        var editedDriver = new BlockDriver(edited, 256);
        plainDriver.Process([PluginEvent.NoteOn(0, 0, 69, 127)]);
        editedDriver.Process([PluginEvent.NoteOn(0, 0, 69, 127)]);

        for (var b = 0; b < 12; b++)
        {
            if (b is 4 or 7)
            {
                // The value it already has: only a disturbance of the stream (a skipped sample) could change the output.
                await edited.SetParameterAsync(0, 0.5, Ct);
            }

            plainDriver.Process();
            editedDriver.Process();
            Assert.Equal(plainDriver.Output, editedDriver.Output);
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Transpose_TransposesNotes_AndTheNoteOffFollowsItsNoteOn(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var transpose = await host.CreateRunningAsync(Request(plugins["Test Transpose"], format, 0, 0));
        await transpose.SetParameterAsync(0, (7 + 24) / 48.0, Ct);
        var driver = new BlockDriver(transpose, Frames);

        driver.Process([PluginEvent.NoteOn(0, 2, 60, 100), PluginEvent.NoteOff(10, 2, 60)]);
        driver.Process();

        Assert.Equal(ProcessOutcome.Processed, driver.LastOutcome.Outcome);
        Assert.Equal([PluginEvent.NoteOn(0, 2, 67, 100), PluginEvent.NoteOff(10, 2, 67)], driver.OutputEvents.ToArray());
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task Transpose_RenderedOffline_MovesTheNotesOnTheTimeline(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var transpose = await host.CreateRunningAsync(Request(plugins["Test Transpose"], format, 0, 0));
        ImmutableArray<TimelineEvent> events = [new(100, PluginEvent.NoteOn(0, 0, 60, 90)), new(5000, PluginEvent.NoteOff(0, 0, 60))];

        var rendered = await transpose.RenderEventsAsync(null, [new ParameterValue(0, (-5 + 24) / 48.0)], 6000, [new TimelineTempo(0, 120)], events, [], Ct);

        Assert.Equal([new TimelineEvent(100, PluginEvent.NoteOn(0, 0, 55, 90)), new TimelineEvent(5000, PluginEvent.NoteOff(0, 0, 55))], rendered.Events.ToArray());
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task State_CapturedFromOneInstance_RestoresIntoANewOne(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var first = await host.CreateRunningAsync(Request(plugins["Test Gain"], format, 2, 2));
        await first.SetParameterAsync(0, 0.125, Ct);
        await first.SetParameterAsync(1, 1.0, Ct);

        var snapshot = await first.CaptureStateAsync(Ct);
        Assert.Equal($"bluestone.{format}-state", snapshot.State.Format);
        var second = await host.CreateRunningAsync(Request(plugins["Test Gain"], format, 2, 2) with { RestoreFrom = snapshot });

        Assert.Null(second.LastStateRestoreError);
        var values = await second.GetParametersAsync(Ct);
        Assert.Equal(0.125, values.Single(v => v.Id == 0).Value, 6);
        Assert.Equal(1.0, values.Single(v => v.Id == 1).Value, 6);
        var driver = new BlockDriver(second, Frames);
        Array.Fill(driver.Input, 1.0f);
        driver.Process();
        driver.Process();
        Assert.All(driver.Output, s => Assert.Equal(-0.25f, s));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task CorruptState_IsReported_AndTheInstanceStillRuns(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var bad = new PluginStateSnapshot(plugins["Test Gain"], new PluginStateData($"bluestone.{format}-state", [1, 2, 3]), [], DateTimeOffset.UnixEpoch);

        var gain = await host.CreateRunningAsync(Request(plugins["Test Gain"], format, 2, 2) with { RestoreFrom = bad });

        Assert.NotNull(gain.LastStateRestoreError);
        Assert.Equal(PluginInstanceState.Running, gain.Status.State);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task KillingTheWorker_LeavesSilence_AndRestartRestoresStateAndParameters(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var gain = await host.CreateRunningAsync(Request(plugins["Test Gain"], format, 2, 2));
        await gain.SetParameterAsync(0, 0.25, Ct);
        await gain.CaptureStateAsync(Ct);
        await gain.SetParameterAsync(1, 1.0, Ct);
        var driver = new BlockDriver(gain, Frames);
        Array.Fill(driver.Input, 1.0f);
        driver.Process();
        driver.Process();
        Assert.All(driver.Output, s => Assert.Equal(-0.5f, s));

        KillProcess(gain.WorkerProcessId!.Value);
        await WaitForStateAsync(gain, PluginInstanceState.Unavailable);
        Assert.Equal(UnavailableReason.Crashed, gain.Status.Reason);
        Assert.Equal(ProcessOutcome.Unavailable, driver.Process().Outcome);
        Assert.All(driver.Output, s => Assert.Equal(0.0f, s));

        Assert.Equal(PluginInstanceState.Running, (await gain.RestartAsync(Ct)).State);
        host.Track(gain);
        driver.Process();
        driver.Process();
        Assert.All(driver.Output, s => Assert.Equal(-0.5f, s));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task OpeningAnEditor_OnAPluginWithoutOne_IsRefusedWithAReason(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var gain = await host.CreateRunningAsync(Request(plugins["Test Gain"], format, 2, 2));

        var error = await Assert.ThrowsAsync<PluginHostException>(() => gain.OpenEditorAsync("Test Gain", Ct));

        Assert.Equal(ErrorCode.NotSupported, error.Code);
        Assert.False(gain.IsEditorOpen);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task ClosingAnOpeningEditor_RetiresTheGenerationEvenIfOpenArrivesLater(string format)
    {
        await using var host = new PluginTestHost();
        var plugins = await ScanAsync(host, format);
        var gain = await host.CreateRunningAsync(Request(plugins["Test Gain"], format, 2, 2));
        var worker = gain.Link!.Worker;
        const long generation = 1;

        var close = await host.Manager.RequestAsync(worker, new CloseEditor(gain.Id, generation), Ct);
        var lateOpen = await host.Manager.RequestAsync(worker, new OpenEditor(gain.Id, "Test Gain", generation), Ct);

        Assert.IsType<Ack>(close);
        Assert.Equal(ErrorCode.InvalidRequest, Assert.IsType<ErrorReply>(lateOpen).Code);
    }

    [Fact]
    public async Task AModuleThatIsNotAPlugin_IsReportedAsAFailure_NotQuarantined()
    {
        await using var host = new PluginTestHost();
        var bundle = Path.Combine(host.Directory, "Broken.vst3");
        Directory.CreateDirectory(Path.Combine(bundle, "Contents", "MacOS"));
        await File.WriteAllTextAsync(Path.Combine(bundle, "Contents", "MacOS", "Broken"), "not a binary", Ct);
        using var scanner = new PluginScanner(new PluginScannerOptions(Path.Combine(host.Directory, "scan")));

        var result = await scanner.RescanAsync(bundle, ignoreQuarantine: false, Ct);

        Assert.Equal(ModuleScanStatus.Failed, result.Status);
        Assert.Contains(result.Failure!.Kind, new[] { ScanFailureKind.Malformed, ScanFailureKind.Unsupported });
        Assert.Empty(scanner.Quarantined);
    }
}
