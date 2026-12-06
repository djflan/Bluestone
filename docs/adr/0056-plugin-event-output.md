# 0056. A plugin with an event output replaces the chain's events

- Status: Accepted; amends 0028, 0035, 0037, and 0044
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
  it per definition, as it does a plugin's parameter list, and refines the definition (`DefinitionOf` gains the flag)
  every time an instance reaches Running: first start, restart, or recovery. A change bumps the catalog version and
  makes `ShapesThePlan` true for the device, so the app takes the catalog again and recompiles the plan, the live
  routes, and the audio graph. Before any instance has reported, the kind's default applies. Nothing is persisted.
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
  - Into a plugin node, delivery is in the same block, every class (system exclusive up to the exchange's bound) at its
    own frame: the graph gets an event edge (`ConnectEvents`), which orders the source first and carries its latency,
    plus the latency of plugin MIDI effects on the route, into delay compensation but no audio. The source runs at
    pipeline depth 1 only when it feeds a plugin instrument; in process the instance's depth is changed to match
    (`PluginInstance.RequestPipelineDepth`), and plugin MIDI effects on live routes run at depth 1 as the engine runs
    them. Same-block delivery is the default on the measurement below. Every collect in a block shares one budget
    (`CollectBudget`, 0.6 of the block): the engine process's callback always, and Bluestone's own process when it
    renders in the device callback (no render-ahead queue); with a queue, the queue absorbs the waits (ADR 0049). So a
    stalled second worker cannot hold the callback past the budget in either process. The engine's instance falls back to
    depth 2 after repeated misses; an in-process instance does not yet (each miss is a silent block).
  - The alternative, the edge delayed one block (compensated, `AudioGraphRealizer.DelayEventsOneBlock`), is built and
    tested at the realizer (the source's event output holds a block, and the source's way to the master is one block
    longer) but is code-only: no setting or measurement switches it on. Switching it hands the held block on with the
    context it was made in, so no note-off is lost.
  - Measurement behind the same-block default: macOS (Apple M5 Max), engine path, reference plugins
    (reference.transpose depth 1 → reference.sine depth 1) in real worker processes, 48 kHz, 30 s ×2 per config. 64
    frames: single plugin p99 56–57 µs; serial source→instrument p50 57–58, p99 110, max 203 µs; 0 of 66,375 blocks
    over the 800 µs collect budget. 128 frames: serial p99 110, max 120 µs; 0 misses. The engine's allocation check
    (`--check-allocations`, AOT) passed with 0 bytes. Not measured: Windows/Linux, native or heavy-DSP plugins, real
    device callbacks.
  - To an external output, delivery is the next pump of the MIDI thread (at least one block), at the start of the pumped
    block: sample offsets are lost there, and system exclusive is not sent to an output from a source route. Both are
    known limitations.
  - Channel filters and remaps on the connections a route follows are applied as `SignalGraph` maps them (engine
    protocol 15 carries the table); connections the validator rejects are not followed.
  - **The source owns its note-offs.** A transport stop or jump does not force releases on a route whose source still
    renders; the source's schedule relocates and sends them. The route releases what it sounded only when the source did
    not render the block, failed, was removed or replaced (rebinding discards events queued by the old binding), or went
    quiet past a heartbeat toward an external output. Releases cover pedals (CC 64) as well as notes, counted per key,
    and are never dropped: a full queue drops note-ons before note-offs and keeps a release owed until it is delivered.
  - Routes bind to a new graph's nodes before it is published, every plugin node whether or not its audio reaches the
    master, so the first block of a new graph already plays them.
  - An event edge that would close a loop (the target's audio reaches the source) is refused with a graph problem, in
    both planners; nothing is sent on it rather than a block late.
  - A source that cannot deliver puts out nothing and releases the notes it put out. It does not pass its input on.
  - A plugin MIDI effect serves one source route at a time. A route or destination left out because its effect is
    claimed by another is reported (`LiveInput.RouteProblems`), and only routes that can play claim effects. Sharing one
    effect between several routes is backlogged.
- **Fail silent.** A plugin whose output replaces its input (a MIDI effect, or one known to produce events) that cannot
  run, because it has no instance, no renderer, or a block it cannot take, puts out nothing of what it handles and
  releases what it sounded: `StageKind.Silent` at plan time, a silent stage on live routes in process and in the engine.
  Only an explicit bypass passes input on.
- **Event-only racks.** A chain that holds a run-time source feeding a plugin instrument is built into the audio
  graph even when nothing audible reaches it, so the source has a node to drive its routes.
- **Graph-owned route snapshots (engine protocol 19).** Each graph submission carries the live route specs that depend
  on its plugin nodes and junction positions. The engine installs those routes with the accepted graph, before its
  first render block; while a replacement is pending or rejected, the accepted graph's routes and observations remain
  active. This prevents a live route from binding new junctions to an older graph. Graph-independent external-MIDI
  routes still update immediately. A source-only route can observe a built-in transformed tail without a MIDI
  destination, but an unsunk plugin MIDI effect is not started solely to drive telemetry.
- **After a run-time source in the plan,** out-of-process stages on that branch are not rendered at plan time on the
  source's output (`Stage.FedAtRunTime`), since the live route already runs them on it. Events brought in after the
  source (a Note Source receiving another track) are still rendered through them at plan time, and only those: the
  live route does not carry them (its Note Source stage does not import what it receives), so nothing is processed
  twice. With none, the stage is not rendered, so an effect that makes events from nothing is not doubled. Run-time
  plugin stages on routes are given the song's transport (position, tempo, playing), not a clock of their own: on a
  route into an instrument, the audio block's; on a route the MIDI thread pumps to an output, the song position at the
  pumped block's start while the song plays (the route's own frame count while it is stopped).
- **Rejected: rendering instruments at plan time like MIDI effects.** It loads a second instance at every compile,
  cannot render output that depends on audio or a sidechain, and diverges from the heard instance for plugins that
  randomize or humanize.
- **Bypass** is pure pass-through everywhere: `ChainRunner` and `SignalPresence` skip the device, the audio graph adds no
  node, and route planning goes past it, so no route starts there and the routes it fed are released.
- **Presence.** After a plugin that produces events, `SignalPresence.Through` holds only the transmitted classes it
  handles, since its output replaces what it was given (it may make events from nothing), so event connections from its
  junction validate.

## Consequences

- Engine protocol 17: `SetRoute` names its source (a track's input or a device's output), plugin route stages carry the
  classes they handle (the engine hard-codes notes today) and their channel maps, and graph descriptions gain
  `ConnectEvents` with its delay in frames (introduced in graph image version 7).
- Engine protocol 18 allows source-only observation routes; protocol 19 carries graph-dependent route specs with the
  graph so route execution and junction membership change only when that graph is accepted. Saved project files and
  graph image version 8 are unchanged.
- Junction note lamps follow actual run-time events, including autonomous sources while transport is stopped. Each
  route owns fixed per-channel/key counters at its input and after its stages; plugin outputs own independent counters.
  Note-offs decrement overlapping note-ons, and channel resets and route releases clear state. Readers combine
  lock-free held flags, never writers' counters. Failed publishers reset telemetry independently of their bounded
  release ledgers. Failure-version metadata travels beside queued events, preserving their MIDI payload and order;
  telemetry ignores older note generations and retired releases so delayed cleanup cannot clear a recovered same-key note.
  On a source-generation change, old observations are cleared before the current block is processed, allowing opaque
  plugin stages to repopulate their junctions from the events they actually emit. Controller versions do not reset note
  counters because controllers can bypass note stages.
  A publisher that stops rendering or processing expires after the
  routes' 250 ms heartbeat; a transport stop alone does not clear a source that still renders.
  `SetRoute.Junctions` carries junction positions; external-MIDI routes can refresh them without replacing a route
  whose processing stages are unchanged. Watched `AudioStatus` junction meters carry held-note flags and separately
  identify whether an audio meter exists, including note-only reports while audio is off. Graph image version 8 carries
  transparent junctions' note-source mappings with the graph they describe. Applying a graph or replacing the audio
  stream invalidates its old note observations; only routes independent of the audio graph report while audio is off.
  Ordinary playback still uses valid compiled note ranges;
  track-wide live keys light only the input, never downstream junctions. Offline renders drive source routes from
  the audio context.
- A plugin's first instantiation can change its definition and the routes after it once.
- Events a MIDI effect cannot be sent (banked program changes, SysEx over the limit) are dropped with a diagnostic, no
  longer passed around it.
