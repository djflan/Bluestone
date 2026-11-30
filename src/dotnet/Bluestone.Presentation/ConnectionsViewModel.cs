using System.Collections.ObjectModel;
using Bluestone.Application.Editing;
using Bluestone.Domain.Devices;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Routing;
using Bluestone.Domain.Sequencing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Bluestone.Presentation;

/// <summary>Where a new connection starts: the track's output (the end of its chain) or after one of its devices.</summary>
public sealed record SourceOption(SignalNode Node, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Where a new connection can go, and which signal it carries there.</summary>
public sealed record DestinationOption(SignalNode Node, SignalKind Kind, string Name)
{
    public override string ToString() => Name;
}

/// <summary>A connection as the inspector lists it.</summary>
public sealed record ConnectionRow(ConnectionId Id, string Text, string Detail, bool IsIncoming);

/// <summary>
/// The routing inspector for the selected track, or for the rack being edited (ADR 0023): what it sends and
/// where, what it receives, and a way to add a connection from its output or from one of its devices. It edits the project's one
/// connection list, the same list the Device View's indicators show, and refuses connections that would
/// not work or would feed back.
/// </summary>
public sealed partial class ConnectionsViewModel : ObservableObject
{
    private readonly MainViewModel _owner;

    // Every destination for the selected owner; Destinations shows those the current Source can feed.
    private readonly List<DestinationOption> _allDestinations = [];
    private Project? _project;
    private bool _syncing;

    internal ConnectionsViewModel(MainViewModel owner) => _owner = owner;

    public ObservableCollection<ConnectionRow> Outgoing { get; } = [];

    public ObservableCollection<ConnectionRow> Incoming { get; } = [];

    public ObservableCollection<SourceOption> Sources { get; } = [];

    public ObservableCollection<DestinationOption> Destinations { get; } = [];

    public IReadOnlyList<ChannelOption> ChannelChoices { get; } = ChannelOption.All;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    public partial SourceOption? Source { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    public partial DestinationOption? Destination { get; set; }

    /// <summary>The channel the new connection forces, or the first choice to keep each event's channel.</summary>
    [ObservableProperty]
    public partial ChannelOption? Channel { get; set; }

    [ObservableProperty]
    public partial bool HasTrack { get; private set; }

    /// <summary>The section's one-line state when closed: "2 out · 1 in", or "None".</summary>
    public string Summary => (Outgoing.Count, Incoming.Count) switch
    {
        (0, 0) => "None",
        (var o, 0) => $"{o} out",
        (0, var i) => $"{i} in",
        var (o, i) => $"{o} out · {i} in",
    };

    /// <summary>Raised when a device's routing indicator asks to show this inspector.</summary>
    public event EventHandler? ShowRequested;

    internal void Sync(Project project, TrackId? track, DeviceChainId? rack = null)
    {
        Outgoing.Clear();
        Incoming.Clear();
        SignalNode node;
        DeviceChain? chain;
        string name;
        if (rack is { } rackId && project.FindChain(rackId) is { Owner.Kind: ChainOwnerKind.Rack } rackChain)
        {
            node = SignalNode.Rack(rackId);
            chain = rackChain;
            name = DeviceViewViewModel.RackName(rackChain);
        }
        else if (track is { } id && project.Sequence.FindTrack(id) is { } found)
        {
            node = SignalNode.Track(id);
            chain = project.ChainOf(id);
            name = found.Name;
        }
        else
        {
            HasTrack = false;
            _project = null;
            _allDestinations.Clear();
            Sources.Clear();
            Destinations.Clear();
            OnPropertyChanged(nameof(Summary));
            return;
        }

        HasTrack = true;
        _project = project;
        foreach (var connection in project.Connections)
        {
            var fromHere = connection.Source == node || (chain is not null && connection.Source.IsInside(chain));
            if (fromHere)
            {
                var from = connection.Source == node ? string.Empty
                    : connection.Source.Kind == SignalNodeKind.ChainInput ? "Input: "
                    : $"After {SignalRoutingValidator.Describe(project, connection.Source)}: ";
                var tap = IsTrackInputTap(connection) ? " input" : string.Empty;
                var pre = IsPreFader(connection) ? " (pre-fader)" : string.Empty;
                Outgoing.Add(new ConnectionRow(connection.Id, $"{from}{Kind(connection)}{pre} → {SignalRoutingValidator.Describe(project, connection.Destination)}{tap}", Mapping(connection), false));
            }
            else if (connection.Destination == node || (chain is not null && connection.Destination.IsInside(chain)))
            {
                var into = connection.Destination == node ? string.Empty : $" (into {SignalRoutingValidator.Describe(project, connection.Destination)})";
                var pre = IsPreFader(connection) ? " (pre-fader)" : string.Empty;
                Incoming.Add(new ConnectionRow(connection.Id, $"{Kind(connection)} ← {SignalRoutingValidator.Describe(project, connection.Source)}{pre}{into}", Mapping(connection), true));
            }
        }

        OnPropertyChanged(nameof(Summary));
        var source = Source?.Node;
        var destination = Destination;
        // Rebuilding the lists can clear the selections through their bindings; the choices are restored below.
        _syncing = true;
        try
        {
            SyncOptions(project, node, chain, name, source);
        }
        finally
        {
            _syncing = false;
        }

        ShowDestinations(destination);
        Channel ??= ChannelOption.All[0];
    }

    private void SyncOptions(Project project, SignalNode node, DeviceChain? chain, string name, SignalNode? source)
    {
        Sources.Clear();
        // In signal order: the chain's input, the point after each device, and the output (the usual choice).
        if (chain is { Devices.Length: > 0 })
        {
            Sources.Add(new SourceOption(SignalNode.ChainInput(chain.Id), $"{name} input (before devices)"));
        }

        foreach (var device in chain?.Devices ?? [])
        {
            Sources.Add(new SourceOption(SignalNode.Device(device.Id), $"After {device.DisplayName}"));
        }

        // A track's output into an audio input (an internal route) is taken at the end of its chain, before its fader;
        // only its routed output to the Master or a bus goes through the fader.
        var stripped = node.Kind == SignalNodeKind.Track && project.Sequence.FindTrack(node.AsTrack())?.AudioStrip is not null;
        var output = new SourceOption(node, stripped ? $"{name} output (pre-fader into audio inputs)" : $"{name} output");
        Sources.Add(output);
        Source = Sources.FirstOrDefault(s => s.Node == source) ?? output;

        _allDestinations.Clear();
        foreach (var other in project.Sequence.Tracks.Where(t => SignalNode.Track(t.Id) != node))
        {
            _allDestinations.Add(new DestinationOption(SignalNode.Track(other.Id), SignalKind.Events, $"Track: {other.Name}"));
        }

        // A track's audio input can listen to another point in the project (an internal route, ADR 0037): what arrives
        // there joins the track's own audio before its devices. It does not change where the track outputs.
        foreach (var other in project.Sequence.Tracks.Where(t => t.AudioStrip is not null && SignalNode.Track(t.Id) != node))
        {
            _allDestinations.Add(new DestinationOption(SignalNode.Track(other.Id), SignalKind.Audio, $"Track: {other.Name} · audio input"));
        }

        foreach (var other in project.Chains.Where(c => c.Owner.Kind == ChainOwnerKind.Rack && SignalNode.Rack(c.Id) != node))
        {
            _allDestinations.Add(new DestinationOption(SignalNode.Rack(other.Id), SignalKind.Events, $"Rack: {DeviceViewViewModel.RackName(other)}"));
        }

        foreach (var instrument in project.Instruments)
        {
            foreach (var port in instrument.Ports)
            {
                _allDestinations.Add(new DestinationOption(SignalNode.ExternalPart(instrument.Id, port.Id), SignalKind.Events, instrument.Ports.Length == 1 ? $"Instrument: {instrument.Name}" : $"Instrument: {instrument.Name} · {port.Name}"));
            }
        }

        // Device inputs (a receiver's source, a plugin's sidechain), anywhere in the project, in chain order.
        foreach (var other in project.Chains)
        {
            foreach (var device in other.Devices)
            {
                foreach (var port in _owner.Devices.Find(device.Definition.Id)?.Inputs ?? [])
                {
                    _allDestinations.Add(new DestinationOption(SignalNode.DeviceInput(device.Id, port.Id), port.Kind, $"Device: {SignalRoutingValidator.Describe(project, SignalNode.Device(device.Id))} · {port.Name}"));
                }
            }
        }

        _allDestinations.Add(new DestinationOption(SignalNode.Master, SignalKind.Audio, "Master"));
    }

    partial void OnSourceChanged(SourceOption? value)
    {
        if (!_syncing)
        {
            ShowDestinations(Destination);
        }
    }

    // An audio destination (a track's audio input, a Note or Audio Source's, a sidechain, Master) is offered only when the
    // source has audio there.
    private void ShowDestinations(DestinationOption? destination)
    {
        var audio = Source is { } source && _project is { } project
            && SignalFlow.PresenceOf(project, source.Node, _owner.Devices.Lookup).Carries(SignalKind.Audio);
        Destinations.Clear();
        foreach (var option in _allDestinations)
        {
            if (audio || !IsAudioInput(option))
            {
                Destinations.Add(option);
            }
        }

        Destination = Destinations.FirstOrDefault(d => d == destination);
    }

    private static bool IsAudioInput(DestinationOption option) =>
        option is { Kind: SignalKind.Audio, Node.Kind: SignalNodeKind.Track or SignalNodeKind.DeviceInput or SignalNodeKind.Master };

    /// <summary>Shows the inspector with <paramref name="device"/>'s output as the source of the next connection.</summary>
    internal void RouteFrom(DeviceId device) => RouteFrom(SignalNode.Device(device));

    /// <summary>Shows the inspector with <paramref name="node"/> (a junction of the selected chain) as the source of the next connection.</summary>
    internal void RouteFrom(SignalNode node)
    {
        Source = Sources.FirstOrDefault(s => s.Node == node) ?? Source;
        ShowRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private void Connect()
    {
        if (Source is not { } source || Destination is not { } destination)
        {
            return;
        }

        var mapping = destination.Kind == SignalKind.Events && Channel?.Channel is { } forced ? ChannelMapping.ForceTo(forced) : ChannelMapping.Preserve;
        var audioPurpose = destination.Kind == SignalKind.Audio && destination.Node.Kind is SignalNodeKind.DeviceInput or SignalNodeKind.Track
            ? AudioRoutePurpose.Internal
            : AudioRoutePurpose.Output;
        var connection = SignalConnection.Create(destination.Kind, source.Node, destination.Node) with { Mapping = mapping, AudioPurpose = audioPurpose };
        if (_owner.Execute(RoutingCommands.Connect(connection, _owner.Devices.Lookup)))
        {
            Destination = null;
        }
    }

    private bool CanConnect() => Source is not null && Destination is not null;

    [RelayCommand]
    private void Disconnect(ConnectionRow? row)
    {
        if (row is not null)
        {
            _owner.Execute(RoutingCommands.Disconnect(row.Id));
        }
    }

    // An internal audio route from a track takes the end of its chain, before the track's strip.
    private static bool IsPreFader(SignalConnection connection) =>
        connection is { Kind: SignalKind.Audio, AudioPurpose: AudioRoutePurpose.Internal, Source.Kind: SignalNodeKind.Track };

    private static bool IsTrackInputTap(SignalConnection connection) =>
        connection is { Kind: SignalKind.Audio, AudioPurpose: AudioRoutePurpose.Internal, Destination.Kind: SignalNodeKind.Track };

    private static string Kind(SignalConnection connection) => connection.Kind switch
    {
        SignalKind.Events => "Events",
        SignalKind.Audio when connection.AudioPurpose == AudioRoutePurpose.Send => "Send",
        _ => "Audio",
    };

    private static string Mapping(SignalConnection connection)
    {
        if (connection.Kind == SignalKind.Audio)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (!connection.Mapping.Only.IsEmpty)
        {
            parts.Add("only ch " + string.Join(", ", connection.Mapping.Only));
        }

        if (connection.Mapping.Force is { } force)
        {
            parts.Add($"ch {force}");
        }

        parts.AddRange(connection.Mapping.Remap.Select(r => $"ch {r.From} → {r.To}"));
        if (connection.Voice is { } voice)
        {
            parts.Add($"voice {voice.BankId} {voice.Program.Number}");
        }

        return parts.Count == 0 ? "each event's own channel" : string.Join(" · ", parts);
    }
}
