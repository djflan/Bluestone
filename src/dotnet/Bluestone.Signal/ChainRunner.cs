using System.Collections.Immutable;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Sequencing;
using Bluestone.Domain.Time;

namespace Bluestone.Signal;

/// <summary>Sees the signal at points inside a chain, for routing taps and instrument inputs.</summary>
public interface IChainObserver
{
    /// <summary>The events after <paramref name="device"/>: what a tap on it sends.</summary>
    void AfterDevice(DeviceId device, ReadOnlySpan<SignalEvent> events);

    /// <summary>
    /// The events an instrument with no in-process implementation plays. Classes it passes through
    /// (<see cref="DeviceDefinition.PassesThrough"/>, notes by default) also continue down the chain.
    /// </summary>
    void InstrumentInput(DeviceId device, ReadOnlySpan<SignalEvent> events);
}

/// <summary>
/// Supplies what a device's event input receives (a Note Source's source, ADR 0037). An <see cref="IChainObserver"/> that
/// also implements this is asked once per run for each device with an event input, at that device, so it can hand over
/// points of the same chain it has just seen.
/// </summary>
public interface IChainReceiver
{
    /// <summary>Appends to <paramref name="output"/> the events <paramref name="device"/> receives, in any order.</summary>
    void Receive(DeviceId device, SignalBuffer output);
}

/// <summary>How the runner treats one device of a chain.</summary>
public enum StageKind
{
    /// <summary>Run by an in-process processor (a built-in device).</summary>
    Processor,

    /// <summary>
    /// An instrument (events in, no events out) that runs elsewhere: a plugin worker, or nowhere yet. The
    /// classes it handles are handed to <see cref="IChainObserver.InstrumentInput"/>; those it passes through
    /// (notes, unless its definition says otherwise) also go on to the next device, so instruments can layer.
    /// </summary>
    Instrument,

    /// <summary>Changes no events here: bypassed, audio only, or not installed.</summary>
    Transparent,

    /// <summary>
    /// Run out of Bluestone's process by the catalog's <see cref="IOutOfProcessRenderer"/> (a plugin MIDI effect in its
    /// worker). If that fails, its events pass through unchanged and the failure is reported.
    /// </summary>
    OutOfProcess,

    /// <summary>
    /// A plugin that makes audio and events (an instrument or audio effect with an event output, ADR 0056). It plays the
    /// classes it handles (<see cref="IChainObserver.InstrumentInput"/>, so its audio node is fed), and its output exists
    /// only while it runs, so nothing continues in the plan after it.
    /// </summary>
    RunTime,

    /// <summary>
    /// A plugin MIDI effect nothing can run here (no worker, or no renderer): its output replaces its input (ADR 0056), so
    /// the classes it handles go nowhere until it runs; only bypassing it passes them on.
    /// </summary>
    Silent,
}

/// <summary>
/// Runs the event side of one device chain, first device to last (ADR 0022, ADR 0037). Each device gets only the
/// event classes its definition handles; everything else (SysEx, controllers, whatever it does not
/// declare) goes around it and is merged back in canonical order, as do the handled classes the device passes
/// through (an instrument's notes). A bypassed device is skipped entirely.
/// </summary>
/// <remarks>
/// The runner owns its buffers and reuses them, so once they have grown to the size of the signal, a run
/// allocates nothing beyond the new events devices create. It is built from project state and is not
/// project state: rebuild it when the chain changes. Not thread-safe.
/// </remarks>
public sealed class ChainRunner
{
    private readonly Stage[] _stages;
    private readonly SignalBuffer _current = new();
    private readonly SignalBuffer _next = new();
    private readonly SignalBuffer _handled = new();
    private readonly SignalBuffer _produced = new();
    private readonly SignalBuffer _around = new();
    private readonly SignalBuffer _received = new();
    private readonly SignalBuffer _inBlock = new();
    private readonly List<SignalDiagnostic> _outOfProcessReports = [];
    private readonly TempoMap _tempo;
    private readonly Ppqn _ppqn;

    /// <param name="chain">The chain to run.</param>
    /// <param name="catalog">The definitions and processors; its renderer, if any, runs out-of-process devices.</param>
    /// <param name="ppqn">The sequence's resolution.</param>
    /// <param name="tempo">The sequence's tempo map, which out-of-process devices need to place events in time.</param>
    public ChainRunner(DeviceChain chain, DeviceCatalog catalog, Ppqn ppqn, TempoMap? tempo = null)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(catalog);
        Chain = chain;
        _ppqn = ppqn;
        _tempo = tempo ?? TempoMap.Constant(ppqn, Tempo.Default);
        var stages = new Stage[chain.Devices.Length];
        var diagnostics = ImmutableArray.CreateBuilder<SignalDiagnostic>();
        var afterRunTime = false;
        for (var i = 0; i < stages.Length; i++)
        {
            var stage = CreateStage(chain.Devices[i], catalog, ppqn, diagnostics);

            // After a run-time source, the chain's events are what it puts out while it runs (ADR 0056): the live route
            // from it runs the effects that follow, so the plan renders them only on the events brought in after the
            // source (a Note Source's), which the live route does not carry, and never on nothing.
            stages[i] = afterRunTime && stage.Kind == StageKind.OutOfProcess ? stage with { FedAtRunTime = true } : stage;
            afterRunTime |= stage.Kind == StageKind.RunTime && !stage.Device.IsBypassed;
        }

        _stages = stages;
        Diagnostics = diagnostics.ToImmutable();
    }

    public DeviceChain Chain { get; }

    /// <summary>What was found while building the runner: devices that are not installed or that run only in a worker.</summary>
    public ImmutableArray<SignalDiagnostic> Diagnostics { get; }

    public StageKind KindOf(DeviceId device)
    {
        foreach (var stage in _stages)
        {
            if (stage.Device.Id == device)
            {
                return stage.Kind;
            }
        }

        throw new KeyNotFoundException($"Device {device} is not in this chain.");
    }

    /// <summary>Whether parameter changes for <paramref name="device"/> are applied here (it has an in-process processor).</summary>
    public bool Processes(DeviceId device)
    {
        foreach (var stage in _stages)
        {
            if (stage.Device.Id == device)
            {
                return stage.Processor is not null;
            }
        }

        return false;
    }

    /// <summary>
    /// Runs <paramref name="input"/> (in canonical order, inside <paramref name="block"/>) through the chain
    /// and appends the result to <paramref name="output"/>. <paramref name="changes"/> (in position order)
    /// are applied to their processors at their positions, before the events at the same tick; changes for
    /// other devices are ignored, and changes before the block apply at its start.
    /// </summary>
    public void Run(in SignalBlock block, ReadOnlySpan<SignalEvent> input, SignalBuffer output, ReadOnlySpan<ParameterChange> changes = default, IChainObserver? observer = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        _current.Clear();
        _current.AddRange(input);
        foreach (var stage in _stages)
        {
            if (stage.Device.IsBypassed || stage.Kind == StageKind.Transparent)
            {
                if (stage.Processor is not null)
                {
                    ApplyAll(stage, block, changes);
                }

                observer?.AfterDevice(stage.Device.Id, _current.Events);
                continue;
            }

            _handled.Clear();
            _around.Clear();
            foreach (var e in _current.Events)
            {
                var eventClass = EventClassification.Of(e.Event);
                if ((eventClass & stage.Handles) == EventClass.None)
                {
                    _around.Add(e);
                    continue;
                }

                _handled.Add(e);
                if ((eventClass & stage.Thru) != EventClass.None)
                {
                    _around.Add(e);
                }
            }

            if (stage.Kind == StageKind.Instrument)
            {
                observer?.InstrumentInput(stage.Device.Id, _handled.Events);
                SignalBuffer.Swap(_current, _around);
            }
            else if (stage.Kind == StageKind.RunTime)
            {
                observer?.InstrumentInput(stage.Device.Id, _handled.Events);
                _current.Clear();
            }
            else
            {
                _produced.Clear();
                if (stage.Kind == StageKind.Silent || (stage.FedAtRunTime && _handled.Count == 0))
                {
                    // Puts out nothing of what it handles here; what goes around it still does. After a run-time source
                    // the chain holds only events brought in after it (a Note Source's), so with none there is nothing
                    // for the plan to render: the live route runs the effect on the source's output.
                }
                else if (stage.Kind == StageKind.OutOfProcess)
                {
                    // A failed device puts out nothing of what it handles (ADR 0056): what goes around it still does.
                    RunOutOfProcess(stage, block, changes);
                }
                else
                {
                    RunProcessor(stage, block, changes);
                    if (!SignalOrder.IsOrdered(_produced.Events))
                    {
                        SignalOrder.StableSort(_produced.Writable);
                    }

                    if (stage.Receives && observer is IChainReceiver receiver)
                    {
                        // What the connections deliver, one ordered run each, merged with the device's own output (which
                        // goes first on equal keys) rather than appended and sorted, which would be quadratic.
                        _received.Clear();
                        receiver.Receive(stage.Device.Id, _received);
                        _inBlock.Clear();
                        foreach (var e in _received.Events)
                        {
                            if (block.Contains(e.Event.Position))
                            {
                                _inBlock.Add(e);
                            }
                        }

                        if (_inBlock.Count > 0)
                        {
                            SignalOrder.MergeRuns(_inBlock.Events, _received, _next);
                            _next.Clear();
                            SignalOrder.Merge(_produced.Events, _received.Events, _next);
                            SignalBuffer.Swap(_produced, _next);
                        }
                    }
                }

                if (!SignalOrder.IsOrdered(_produced.Events))
                {
                    SignalOrder.StableSort(_produced.Writable);
                }

                _next.Clear();
                SignalOrder.Merge(_produced.Events, _around.Events, _next);
                SignalBuffer.Swap(_current, _next);
            }

            observer?.AfterDevice(stage.Device.Id, _current.Events);
        }

        output.AddRange(_current.Events);
    }

    /// <summary>Forgets every processor's state, for a jump in the timeline.</summary>
    public void Reset()
    {
        foreach (var stage in _stages)
        {
            stage.Processor?.Reset();
        }
    }

    /// <summary>What the processors have to report since the last call (notes dropped, for example). Not for the processing path.</summary>
    public ImmutableArray<SignalDiagnostic> TakeReports()
    {
        var reports = ImmutableArray.CreateBuilder<SignalDiagnostic>();
        reports.AddRange(_outOfProcessReports);
        _outOfProcessReports.Clear();
        foreach (var stage in _stages)
        {
            if (stage.Processor is IReportingProcessor reporting)
            {
                foreach (var message in reporting.TakeReport())
                {
                    reports.Add(new SignalDiagnostic(SignalDiagnosticCode.DeviceReport, $"{stage.Device.DisplayName}: {message}") { Device = stage.Device.Id });
                }
            }
        }

        return reports.ToImmutable();
    }

    // The renderer gets this device's changes and its handled events. If it fails nothing is produced: the device is
    // silent until it runs again (ADR 0056).
    private void RunOutOfProcess(Stage stage, in SignalBlock block, ReadOnlySpan<ParameterChange> changes)
    {
        var own = new List<ParameterChange>();
        foreach (var change in changes)
        {
            if (change.Device == stage.Device.Id && change.Position < block.End)
            {
                own.Add(change);
            }
        }

        var request = new OutOfProcessBlock(stage.Device, stage.Definition!, block, _tempo, _ppqn);
        OutOfProcessResult result;
        try
        {
            result = stage.Renderer!.Render(request, _handled.Events, own.ToArray());
        }
#pragma warning disable CA1031 // The renderer's contract is not to throw; if it does, the chain still must not fail.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            result = OutOfProcessResult.Failed($"could not run ({ex.Message}).");
        }

        if (result.Events is { } events)
        {
            _produced.AddRange(events.AsSpan());
        }

        foreach (var message in result.Messages)
        {
            var text = result.Events is null ? $"{stage.Device.DisplayName}: {message} It puts out nothing until it runs again." : $"{stage.Device.DisplayName}: {message}";
            _outOfProcessReports.Add(new SignalDiagnostic(result.Events is null ? SignalDiagnosticCode.NotProcessedHere : SignalDiagnosticCode.DeviceReport, text) { Device = stage.Device.Id });
        }
    }

    // Splits the block at each change for this device, so a change applies from its own tick onwards.
    private void RunProcessor(Stage stage, in SignalBlock block, ReadOnlySpan<ParameterChange> changes)
    {
        var processor = stage.Processor!;
        var events = _handled.Events;
        var start = block.Start;
        var from = 0;
        foreach (var change in changes)
        {
            if (change.Device != stage.Device.Id || change.Position >= block.End)
            {
                continue;
            }

            if (change.Position > start)
            {
                var until = from;
                while (until < events.Length && events[until].Event.Position < change.Position)
                {
                    until++;
                }

                processor.Process(new SignalBlock(start, change.Position), events[from..until], _produced);
                start = change.Position;
                from = until;
            }

            processor.SetParameter(change.Parameter, change.Value);
        }

        processor.Process(new SignalBlock(start, block.End), events[from..], _produced);
    }

    private static void ApplyAll(Stage stage, in SignalBlock block, ReadOnlySpan<ParameterChange> changes)
    {
        foreach (var change in changes)
        {
            if (change.Device == stage.Device.Id && change.Position < block.End)
            {
                stage.Processor!.SetParameter(change.Parameter, change.Value);
            }
        }
    }

    private static Stage CreateStage(DeviceInstance device, DeviceCatalog catalog, Ppqn ppqn, ImmutableArray<SignalDiagnostic>.Builder diagnostics)
    {
        if (catalog.Find(device.Definition.Id) is not { } definition)
        {
            diagnostics.Add(new SignalDiagnostic(SignalDiagnosticCode.DeviceUnavailable, $"{device.DisplayName} is not installed; events pass through it unchanged.") { Device = device.Id });
            return new Stage(device, StageKind.Transparent, EventClass.None, EventClass.None, null, null, null);
        }

        var consumesEvents = definition.Consumes.HasFlag(SignalKinds.Events) && definition.Handles != EventClass.None;
        if (catalog.CreateProcessor(definition.Id, ppqn) is { } processor)
        {
            foreach (var parameter in definition.Parameters)
            {
                processor.SetParameter(parameter.Id, device.ValueOf(parameter.Id) ?? parameter.DefaultValue);
            }

            return new Stage(device, consumesEvents ? StageKind.Processor : StageKind.Transparent, definition.Handles, definition.PassesThrough, processor, null, null)
            {
                Receives = definition.Inputs.Any(p => p.Kind == SignalKind.Events),
            };
        }

        if (consumesEvents && definition.ProducesAudioAndEvents)
        {
            return new Stage(device, StageKind.RunTime, definition.Handles, EventClass.None, null, null, null);
        }

        if (consumesEvents && !definition.Produces.HasFlag(SignalKinds.Events))
        {
            return new Stage(device, StageKind.Instrument, definition.Handles, definition.PassesThrough, null, null, null);
        }

        if (consumesEvents && catalog.Renderer is { } renderer && renderer.CanRender(device, definition))
        {
            return new Stage(device, StageKind.OutOfProcess, definition.Handles, definition.PassesThrough, null, renderer, definition);
        }

        if (consumesEvents && definition.Origin == DeviceOrigin.Plugin && definition.Produces.HasFlag(SignalKinds.Events))
        {
            if (!device.IsBypassed)
            {
                diagnostics.Add(new SignalDiagnostic(SignalDiagnosticCode.NotProcessedHere, $"{device.DisplayName} is not running in a plugin worker, so plan compilation cannot use it; the events it handles go nowhere until it runs.") { Device = device.Id });
            }

            return new Stage(device, StageKind.Silent, definition.Handles, definition.PassesThrough, null, null, definition);
        }

        if (consumesEvents && !device.IsBypassed)
        {
            var message = definition.Origin == DeviceOrigin.Plugin
                ? $"{device.DisplayName} is not running in a plugin worker, so plan compilation cannot use it; events pass through it unchanged."
                : $"{device.DisplayName} has no processor in this version of Bluestone; events pass through it unchanged.";
            diagnostics.Add(new SignalDiagnostic(SignalDiagnosticCode.NotProcessedHere, message) { Device = device.Id });
        }

        return new Stage(device, StageKind.Transparent, EventClass.None, EventClass.None, null, null, null);
    }

    private sealed record Stage(DeviceInstance Device, StageKind Kind, EventClass Handles, EventClass Thru, ISignalProcessor? Processor, IOutOfProcessRenderer? Renderer, DeviceDefinition? Definition)
    {
        /// <summary>The device has an event input: the runner adds what it receives to what it puts out.</summary>
        public bool Receives { get; init; }

        /// <summary>
        /// An out-of-process device after a run-time source: the live route from the source runs it on the source's
        /// output; the plan renders it only on events brought in after the source, and not at all when there are none.
        /// </summary>
        public bool FedAtRunTime { get; init; }
    }
}
