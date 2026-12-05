# 0056. A plugin with an event output replaces the chain's events

- Status: Proposed; amends 0028, 0035, 0037, and 0044
- Date: 2026-12-05

## Context

ADR 0037 passes a chain's events through every device that does not put events out, and ADR 0028 renders plugin MIDI
effects (notes only) when the plan is compiled. Plugins of any kind can declare an event output: an instrument such as
a chord generator plays its own sound and sends the chords it made, and an audio effect can turn audio into notes.
Bitwig, checked with such plugins, gives the next device exactly what the plugin put out, of every event class, and
nothing the plugin was given. Bluestone sent their output nowhere (`PluginNode` filled an output buffer no one read)
and passed the input on instead.

A plugin says whether it has an event output only when an instance is created (a CLAP output note port, a VST 3 event
output bus), not when it is scanned. Instruments and audio effects run as one instance in the audio graph. MIDI effects
make no audio, are not in the graph, and are rendered at plan time by a fresh copy.

## Decision

- **Capability.** `InstanceCreated.ProducesEvents` (plugin protocol 9) reports the output. `PluginDeviceHost` remembers
  it per definition, as it does a plugin's parameter list, and refines the definition (`DefinitionOf` gains the flag);
  the catalog version changes and the plan recompiles. Before any instance has reported, the kind's default applies.
  Nothing is persisted.
- **The definition is the matrix** (no new abstraction). A plugin whose output replaces events has
  `Produces |= Events`, `Handles = EventClass.Transmitted`, and `EventThru = None`:

  | Kind | Consumes | Produces |
  | --- | --- | --- |
  | MIDI effect (always) | Events | Events |
  | Instrument with event output | Events | Audio, Events |
  | Audio effect with event output | Audio, Events | Audio, Events |

  Other plugins and every built-in device keep ADR 0037's pass-through. `DeviceDefinition.Category` checks audio
  effect, then instrument, then MIDI effect, so a plugin keeps its kind when it gains an event output. The audio side is
  unchanged: the graph already adds an instrument's audio (`Consumes` has no audio) and replaces with an effect's.
- **Plugin instruments get the `sidechain` input** audio effects have (ADR 0037): always declared, so a stored
  connection is valid before an instance reports, and fed to the plugin's first audio input bus, or ignored without one.
- **Two homes for the output.** A MIDI effect stays as ADR 0028 and 0035 have it: rendered at plan time and a route
  stage live, now for every transmitted class. A plugin that makes audio and events is a **run-time event source**:
  - At plan time `ChainRunner` gives it the new `StageKind.RunTime`: it plays what it handles
    (`IChainObserver.InstrumentInput`, so its `PluginNode` schedule is fed) and nothing continues in the plan after it.
  - While running, its `PluginNode` hands each block's output events to the routes that start at the junction after it.
    Those routes are found and run as live routes are (ADR 0035, `LiveRoutePlan`), with the node instead of a track's
    input as source, so built-in devices, plugin MIDI effects, forced channels, other tracks, racks, and external
    instruments all work after it, in playback and live alike. The same instance answers both arrangement and live
    input, as it is heard.
  - Into a plugin node, delivery is in the same block: the graph gets an event edge (`ConnectEvents`), which orders the
    source first and carries its latency into delay compensation but no audio, and a node feeding routes runs at
    pipeline depth 1. If measurement shows the serial round trips do not fit the callback, the edge delays one block
    instead (compensated). To an external output, delivery is the next pump of the MIDI thread (at least one block).
  - A source that cannot deliver puts out nothing and releases the notes it put out. It does not pass its input on.
- **Rejected: rendering instruments at plan time like MIDI effects.** It loads a second instance at every compile,
  cannot render output that depends on audio or a sidechain, and diverges from the heard instance for plugins that
  randomize or humanize.
- **Bypass** is pure pass-through everywhere: `ChainRunner` and `SignalPresence` skip the device, the audio graph adds no
  node, and route planning goes past it, so no route starts there and the routes it fed are released.
- **Presence.** After a plugin that produces events, `SignalPresence.Through` holds the transmitted classes it handles
  (it may make events from nothing), so event connections from its junction validate.

## Consequences

- Engine protocol 15: `SetRoute` names its source (a track's input or a device's output), plugin route stages carry the
  classes they handle (the engine hard-codes notes today), and graph descriptions gain `ConnectEvents`.
- Events after a run-time source exist only while playing: playback note lamps after it are dark (live lamps remain),
  and offline renders must drive its routes from the audio context.
- A plugin's first instantiation can change its definition and the routes after it once.
- Events a MIDI effect cannot be sent (banked program changes, SysEx over the limit) are dropped with a diagnostic, no
  longer passed around it.
