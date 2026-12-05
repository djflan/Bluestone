using System.Collections.Immutable;
using Bluestone.Domain.Midi;
using Bluestone.Domain.Sequencing;

namespace Bluestone.Domain.Devices;

/// <summary>Where a device's implementation runs.</summary>
public enum DeviceOrigin
{
    /// <summary>Code shipped with Bluestone, trusted and run in process.</summary>
    BuiltIn,

    /// <summary>A third-party plugin, hosted in a separate worker process (ADR 0025).</summary>
    Plugin,
}

/// <summary>The usual shapes of device, derived from what a definition takes in and puts out.</summary>
public enum DeviceCategory
{
    /// <summary>Events in, events out: transposer, arpeggiator, filter.</summary>
    MidiEffect,

    /// <summary>Events in, audio out: a synthesizer or sampler.</summary>
    Instrument,

    /// <summary>Audio in, audio out.</summary>
    AudioEffect,

    Other,
}

/// <summary>
/// One parameter of a device: its range, default, and step count. Values are stored normalized
/// (0 to 1, see <see cref="ControlValue.FromFraction"/>) and converted with <see cref="ToPlain"/>.
/// </summary>
public sealed record ParameterDescriptor
{
    public ParameterDescriptor(ParameterId id, string name, double minimum, double maximum, double defaultValue, int steps = 0, string unit = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(unit);
        if (!(minimum < maximum) || double.IsInfinity(minimum) || double.IsInfinity(maximum))
        {
            throw new ArgumentException("A parameter's range must be finite and not empty.", nameof(maximum));
        }

        if (!(defaultValue >= minimum && defaultValue <= maximum))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultValue), defaultValue, "The default must be inside the range.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(steps);
        Id = id;
        Name = name;
        Minimum = minimum;
        Maximum = maximum;
        Default = defaultValue;
        Steps = steps;
        Unit = unit;
    }

    public ParameterId Id { get; }

    public string Name { get; }

    public double Minimum { get; }

    public double Maximum { get; }

    public double Default { get; }

    /// <summary>0 for a continuous parameter; otherwise the number of intervals, so 1 is a switch and 4 has five positions (as in VST3).</summary>
    public int Steps { get; }

    public string Unit { get; }

    /// <summary>The default as a stored value.</summary>
    public ControlValue DefaultValue => ToStored(Default);

    public ControlValue ToStored(double plain) => ControlValue.FromFraction((plain - Minimum) / (Maximum - Minimum));

    /// <summary>The parameter's value in its own units, snapped to its steps when it has them.</summary>
    public double ToPlain(ControlValue stored)
    {
        var fraction = stored.ToFraction();
        if (Steps > 0)
        {
            fraction = Math.Round(fraction * Steps) / Steps;
        }

        return Minimum + (fraction * (Maximum - Minimum));
    }
}

/// <summary>
/// An input of a device that a connection can end at, beside the chain's own signal: a receiver's source or a
/// plugin's sidechain. The device decides what it does with what arrives (mix, replace, or analyse).
/// </summary>
/// <param name="Id">Stable within the definition; stored in connections. At most <see cref="MaxIdLength"/> characters.</param>
/// <param name="Name">What the musician sees.</param>
/// <param name="Kind">The one kind of signal the port takes.</param>
public sealed record DeviceInputPort(string Id, string Name, SignalKind Kind)
{
    public const int MaxIdLength = 64;

    /// <summary>A receiver device's input: events or audio brought into the chain from elsewhere in the project.</summary>
    public const string Receive = "receive";

    /// <summary>A plugin's sidechain (auxiliary audio input bus).</summary>
    public const string Sidechain = "sidechain";
}

/// <summary>
/// What a device is: its identity, what signals it takes in and puts out, which events it handles, and
/// its parameters. A definition is declarative data. The code that runs it belongs to the signal layer
/// (built-in processors) or to a plugin worker, so a project can describe a device whose implementation
/// is not installed.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Consumes"/> is what the device takes out of the signal. Whatever it does not consume passes
/// through to the next device, which is how an audio effect leaves notes alone and a note processor
/// leaves audio alone. For events, <see cref="Handles"/> narrows this further: a device sees, and may
/// replace, only the classes it names; every other event passes through in order (ADR 0022).
/// </para>
/// </remarks>
public sealed record DeviceDefinition
{
    private readonly ImmutableArray<ParameterDescriptor> _parameters = [];
    private readonly ImmutableArray<DeviceInputPort> _inputs = [];

    public required DeviceDefinitionId Id { get; init; }

    public required string Name { get; init; }

    public DeviceOrigin Origin { get; init; }

    public string? Vendor { get; init; }

    public string? Version { get; init; }

    /// <summary>Signal kinds the device takes in. An instrument consumes <see cref="SignalKinds.Events"/>.</summary>
    public SignalKinds Consumes { get; init; }

    /// <summary>Signal kinds the device puts out. An instrument produces <see cref="SignalKinds.Audio"/>.</summary>
    public SignalKinds Produces { get; init; }

    /// <summary>The event classes the device takes in and may change or drop. Unlisted classes pass through.</summary>
    public EventClass Handles { get; init; }

    /// <summary>
    /// Of the classes in <see cref="Handles"/>, those that also continue past the device unchanged, or null for the
    /// usual behavior (<see cref="PassesThrough"/>). A device that must end the note path (a specialized sink) sets
    /// <see cref="EventClass.None"/>; a note effect that should mix its input with its output names the classes.
    /// </summary>
    public EventClass? EventThru { get; init; }

    /// <summary>
    /// The handled classes that continue past the device (ADR 0037). Signals travel through a chain as a parallel
    /// bundle, so an instrument plays the notes it handles and passes them on, and the next instrument can layer on
    /// the same notes; a note effect replaces what it handles with what it puts out.
    /// </summary>
    public EventClass PassesThrough => (EventThru ?? (Category == DeviceCategory.Instrument ? Handles : EventClass.None)) & Handles;

    public ImmutableArray<ParameterDescriptor> Parameters
    {
        get => _parameters;
        init
        {
            var seen = new HashSet<ParameterId>();
            foreach (var parameter in value)
            {
                ArgumentNullException.ThrowIfNull(parameter, nameof(Parameters));
                if (!seen.Add(parameter.Id))
                {
                    throw new ArgumentException($"Parameter {parameter.Id} appears more than once.", nameof(Parameters));
                }
            }

            _parameters = value.IsDefault ? [] : value;
        }
    }

    /// <summary>The device's extra inputs that connections can end at (ADR 0023), beside the chain's own signal.</summary>
    public ImmutableArray<DeviceInputPort> Inputs
    {
        get => _inputs;
        init
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var port in value)
            {
                ArgumentNullException.ThrowIfNull(port, nameof(Inputs));
                ArgumentException.ThrowIfNullOrWhiteSpace(port.Id, nameof(Inputs));
                if (port.Id.Length > DeviceInputPort.MaxIdLength || !seen.Add(port.Id))
                {
                    throw new ArgumentException($"Input port \"{port.Id}\" is too long or appears more than once.", nameof(Inputs));
                }
            }

            _inputs = value.IsDefault ? [] : value;
        }
    }

    public DeviceInputPort? FindInput(string? id)
    {
        foreach (var port in _inputs)
        {
            if (string.Equals(port.Id, id, StringComparison.Ordinal))
            {
                return port;
            }
        }

        return null;
    }

    // Bitwise tests, not HasFlag: this is read for every device on every sync, and HasFlag boxes in unoptimized builds.
    // Audio first, then instrument: a plugin keeps its kind when it also puts out events (ADR 0056).
    public DeviceCategory Category =>
        (Consumes & SignalKinds.Audio) == SignalKinds.Audio && (Produces & SignalKinds.Audio) == SignalKinds.Audio ? DeviceCategory.AudioEffect
        : (Consumes & SignalKinds.Events) == SignalKinds.Events && (Produces & SignalKinds.Audio) == SignalKinds.Audio ? DeviceCategory.Instrument
        : (Consumes & SignalKinds.Events) == SignalKinds.Events && (Produces & SignalKinds.Events) == SignalKinds.Events ? DeviceCategory.MidiEffect
        : DeviceCategory.Other;

    /// <summary>
    /// The device makes audio and events together (a plugin instrument or audio effect with an event output, ADR 0056):
    /// its events exist only while it runs, so plan compilation and live routes treat it as a run-time event source.
    /// </summary>
    public bool ProducesAudioAndEvents => (Produces & (SignalKinds.Audio | SignalKinds.Events)) == (SignalKinds.Audio | SignalKinds.Events);

    public ParameterDescriptor? FindParameter(ParameterId id)
    {
        foreach (var parameter in _parameters)
        {
            if (parameter.Id == id)
            {
                return parameter;
            }
        }

        return null;
    }

    public DeviceReference ToReference() => new(Id, Name, Version);
}
