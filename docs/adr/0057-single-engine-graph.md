# 0057. One engine graph for audio and events

- Status: Accepted
- Date: 2026-12-06

## Context

`AudioHost` realizes an audio graph while `MidiEngine` owns live routes and a separate plan player.
They share plugin exchanges and MIDI outputs without a single publication or lifetime boundary.
In particular, a plugin-source route may be represented both by a scheduling dependency in the
audio image and by a separately attached listener executing route stages. This is the ownership
problem in [#207](https://github.com/djflan/Bluestone/issues/207), not a reason to add another
routing model. [#208](https://github.com/djflan/Bluestone/issues/208) records the owner decisions;
[#209](https://github.com/djflan/Bluestone/issues/209) scopes this proposal. The migration inventory
below is from `bd242c8a826496ca8264d9ceecad3bfa64e60e1c` (engine protocol 15).

## Decision

- **G1 — One runtime for arrangement and live.** Arrangement sources feed raw, unprocessed
  events into the same graph and device instances that live input uses. Export renders the
  same graph offline in isolated instances. At engine cutover this reverses engineering-handoff
  decisions **6** (built-ins at plan compile) and **13** (fresh plugin MIDI effect renders at
  plan compile), and the dependent portions of [0003](0003-deterministic-event-ordering.md)
  and [0028](0028-plugin-midi-effects-at-plan-time.md). It does not reverse canonical source
  ordering, plugin process isolation, or [0056](0056-plugin-event-output.md)'s output semantics.
- **G2 — Thru is event-driven.** An event executor wakes on each arrival (wake signals may
  coalesce) and on scheduled deadlines. Each node has exactly one execution owner; cross-owner
  traffic uses bounded queues. All live-thru event processing, including an effect whose output
  fans out to both hardware MIDI and an audio instrument, is driven without waiting for the
  next audio callback. Block-shaped MIDI effects on that path run as bounded event microblocks
  on the same node owner; the hardware sink receives their due-time output independently of
  when the audio graph consumes its copy. A path whose event generation genuinely depends on
  audio samples is a distinct audio-dependent route and must not be reported as meeting the
  pure-thru target. The ≤2 ms added thru target does not scale with audio buffer size; a route
  that cannot meet it is not silently treated as compliant.
- **G3 — One engine everywhere is part of 1.0.** P3a/P3b/P3c are release work, not P0.
  Windows and macOS remain Tier 1. Linux remains Tier 2: no Linux testing is planned, run, or
  required by these phases; Linux switches at P3c and its timing and hardware behavior remain
  unverified pending community evidence. A Linux-only issue does not gate Windows or macOS.
- **G4 — Audio input lands once.** Finish P0 through P2b-1 before Slice 2
  [#172](https://github.com/djflan/Bluestone/issues/172) builds audio-input ports. Slice 2 adds the
  audio input as a graph node kind, not a parallel monitoring route.

The bar is at least Bitwig parity **for signal flow**, or the stricter Bluestone target in
[0043](0043-timing-targets-and-measurement.md). That includes wire taps at any junction, audio
and note receivers, sidechains, external MIDI/audio I/O and hardware instruments as peers,
latency compensation, and same-graph export. Modulation, the Grid, clip launching and MPE beyond
current support are not in this program. No Rust changes are planned; the graph runs in the
C# NativeAOT engine ([0026](0026-native-technology-policy.md)).

### Runtime model and ownership

- **Node**: one execution identity for a source, device, mix operation or sink. Node kinds
  include arrangement MIDI and audio clips, keyboard/audition and hardware input sources,
  built-in devices, worker-backed plugins (including event-only), receivers, mixer strips,
  Master, and external and internal output sinks. An external instrument compiles to MIDI
  send and, where available, audio-return nodes; this introduces no new saved device kind and
  does not merge profile identity with endpoint binding. A plugin's audio and event ports
  never imply separate instances.
- **Port, wire, tap**: ports have a direction, signal type and shape (event classes, audio
  channels/bus role). A chain's input and every position after a device are junction wire
  identities ([0037](0037-parallel-signal-bundle.md)); a bundle junction has an event wire and
  each applicable audio wire under that identity. Chain continuation and explicit connections
  subscribe to the same wires. Receivers, sidechains, sends, external ports and telemetry
  are taps to an input or observer, not independently executing copies of the upstream chain.
  A tap may apply its saved mapping, gain or addressing. Receivers mix or replace at their
  named input. Preserve the defined plugin binding: audio effects' sidechain goes to the
  auxiliary bus and instruments' sidechain goes to their first audio input ([0056](0056-plugin-event-output.md));
  ignore it if the respective bus is absent rather than routing it to a different bus. Preserve
  format-6 strip/Master routing and the pre-/post-fader boundary of [0055](0055-out-mini-strip-pre-post-fader-boundary.md).
- **Compiler and identity**: Application resolves the saved `SignalConnection`s, catalog,
  endpoints and automation against one project revision and submits a versioned description.
  `Signal` owns validation, capability and built-in processor semantics, `Playback` the
  reusable musical-time/cursor and chase rules. Engine realizes the executable snapshot,
  owns transport mapping, execution, publication and leases; `Audio` supplies rendering,
  DSP/mixing, stream and plugin node primitives without depending on Engine. Engine.Protocol
  carries contracts, not executable code; Plugins/worker retain hosting, lifecycle supervision
  and exchange contracts. MIDI and Platform adapters own wire encoding and OS I/O;
  Presentation consumes telemetry only. Use project IDs and named port/connection identities,
  not traversal indices or endpoint handles, to identify reusable nodes and taps. Generate
  stable IDs for synthetic nodes/ports from the owning project identity and role. Validate
  port shape, fan-in and capacities, and reject zero-delay cycles across **both** media
  (including event → instrument → audio/sidechain → source), reporting what path is silent.
  A missing resource is not permission to reroute or lose saved intent.
- **Ownership assignment**: the event executor owns input merge, event-only processors with
  no block requirement, live-thru effects, and MIDI sink scheduling. A block executor owns
  audio and plugins driven by it, including event-only plugins on block-only paths. Its audio
  callback and no-audio timer are mutually exclusive drivers of that executor, not separate
  owners of node state. For ownership, a live-thru effect has a live path to a MIDI-out sink
  in the prepared graph; an effect feeding only block-owned consumers stays block-owned,
  even when selected for live input. A live-thru MIDI effect that needs block-shaped calls
  uses G2's event microblocks, even if it also feeds the audio graph. For mixed fan-out,
  schedule known arrangement input early enough to enqueue results by the instrument's
  render deadline. Report a missed handoff rather than waiting in the audio callback.
  If the instance cannot run
  in that schedule, report the capability limitation; do not clone it or wait a hidden
  block. Assign by capability/dependency at prepare time, not by whether the next input
  is live or played. Co-locate chains where needed for in-block dependencies; reject a
  schedule that cannot meet a required same-block dependency, rather than blocking on another
  executor or inserting a hidden block of delay. Independent event-only thru branches must not
  wait for the block branch of the same input. A path genuinely dependent on audio output
  generation cannot produce events before that generation; measure that path from the source
  with its sample offsets, separately from pure thru. Workers process the submitted block; only
  the assigned engine owner drives that instance's exchange. A sink's endpoint adapter may
  require a separate I/O thread; that thread consumes dispatch records, not graph state.
- **One processing pass**: merge inputs at the node before processing, and distribute results
  at its output. Do not clone node state per route, input source or executor. Definition
  `Handles`/`PassesThrough` still determines routing by class; an event-producing plugin
  replaces what it handles, an ordinary passing instrument can also sound that input, and an
  explicit bypass passes through. Failed event-producing plugins emit none of their handled
  classes and release what they sounded; unhandled classes still pass. Event-only paths
  remain executable when not connected to Master.

### Prepare, commit, reclaim

1. **Prepare off the live paths and outside locks.** Validate the candidate and its base
   generation, resolve bindings, acquire transaction-owned plugin/exchange and MIDI output
   leases, map/open resources, compile execution order, compensation, chase indexes and
   allocate queues and buffers. Registry gates protect metadata only; no map/unmap, open,
   disposal or wait under a route/registry gate. Lease a specific instance/exchange or
   output generation, not a bare device ID/handle. An independent candidate owns its own
   leases even if another candidate aborts. Reusing an unchanged lease or node does not
   authorize prepare to mutate its published schedules, processor state, delay lines,
   pipeline configuration or listeners. Changes must be staged for the owner, or prepared
   as a replacement. Invalid, incompatible or superseded candidates are aborted off-path;
   an unavailable resource with a defined missing-device policy may publish a diagnosed
   silent node. Neither case partially edits the active snapshot.
2. **Commit once at a block boundary.** Immediately before activation, compare the candidate's
   base generation with the currently published generation as part of the serialized publish
   transaction and check that the request has not been superseded. Abort stale or superseded
   candidates and reclaim their leases off-path; re-prepare only if the request is still
   wanted. Never publish an older candidate merely because activation was deferred.
   Publish a single generation and transfer candidate leases to it. Executor
   work units pin a generation and acknowledge completion. Use an audio boundary, or a virtual
   boundary when no device drives blocks. No waiting for another thread at the boundary:
   pre-stage handoffs and defer activation if a changed owner is not quiescent. The old owner
   acknowledges at a bounded work-unit boundary, not when its ingress happens to be empty;
   keep unrelated work runnable and abort a handoff that cannot activate safely.
   No new owner may touch a retained node
   until its old owner has completed; unrelated old work may drain, but may not deliver into
   the new generation. Carry compatible state by stable identity; removed/rebound paths
   stop taking new starts, cancel stale queued work and release outstanding notes and pedals
   through the old binding before starts on a conflicting replacement. Release obligations
   are preallocated and may drain in bounded batches; do not traverse or tear down an
   unbounded graph at publication. Readiness, activation, and permission to delete a transport
   image are distinct acknowledgments; specify them in the implementation protocol.
3. **Reclaim off the live paths.** Only after all relevant executors, queues, worker slots,
   and endpoint sends (including releases) have acknowledged or otherwise completed may
   retired snapshots give up leases. Stale generation deliveries are rejected and their
   payload credits reclaimed. A queued or scheduled send keeps its endpoint lease until it
   is safe to close; close/reopen/unplug retires a generation, never disposes one still in
   use. Don't substitute a fixed grace period for a completion fence. Final disposal,
   unmapping, diagnostics, and worker recovery are control-side. Panic fences outstanding
   starts, uses the same release path and sweeps channels in order. It does not mutate
   topology, stop transport, or replay held live inputs; fresh input and subsequent
   arrangement events can sound again.

During the transition P1a/P1b introduce this lifecycle while the legacy owners still exist:
their access is by lease and not a second right to drive any plugin exchange. P1a's route-held
output lease protects the engine-side output through route retirement; it does not by itself
protect a forwarded output's Bluestone-side endpoint and local output through the final
`MidiBatch`. P1b completes that close lifecycle: `CloseOutput` blocks new starts and retires
all routes targeting the sink; the engine retains the output through final release dispatch
and sends `OutputClosed(handle)` only after the ordered report path has sent the final batches.
Bluestone retains the forwarded endpoint and local output until it synchronously handles those
batches and then the acknowledgement, disposing the local output only afterward. The
acknowledgement means dispatch through `IMidiOutput.Send`, not physical receiver delivery.
P2c removes the engine's route tables; the snapshot, not a new shadow registry of live routes,
owns their resources and dispatch topology.

### Time, dispatch and overload

- **Three coordinates, one mapping.** Project PPQN ticks and tempo remain authoritative for
  musical time ([0004](0004-musical-time-representation.md)); blocks and offsets use sample frames;
  ingress and dispatch use a shared monotonic host clock. Anchor each block to the transport
  revision and monotonic presentation time for its first frame. A block event's *uncompensated*
  MIDI due time is that time plus its sample offset at the block rate; apply the prepared
  compensation for the path exactly once (do not also count its physical/plugin latency as
  a queue delay). Scheduled arrangement deadlines use the same mapping. Live event-only
  thru uses arrival/now and genuine device deadlines, never the next audio tick. Tempo
  edits/Nudge update the anchor and remap unsent work; they do not rewind monotonic time.
  Preserve fractional timing through conversion and keep positive note lifetimes positive
  across frame quantization. Count-in uses a separate monotonic clock/click source, holds
  song position at the requested nonnegative start with `Playing=false` and tempo at that
  position, and starts arrangement at the count-in deadline. No runtime stage sees negative
  song position; live playing and clicks can continue during count-in.
- **Enqueue-only ingress.** MIDI callbacks, keyboard/audition IPC and other asynchronous
  inputs copy bounded payloads plus source identity, arrival timestamp and sequence into
  preallocated mailboxes, signal work and return. No device processing, attachment, output
  send or route-locked note bookkeeping on the producer thread. The event owner decides
  thru fan-out/feedback suppression and keeps the original note-to-destination association
  for releases across changes of thru target. Record/monitor input taps preserve the arrival
  timestamp, independent of playback placement or monitor compensation. Preserve current
  ingress filtering; accepting a new raw event class at a device boundary requires its own
  capability check. Audio input is an audio-producing source, not an event producer.
- **MIDI output**: a tap to a leased sink carries endpoint generation, event order and
  monotonic due time in bounded dispatch records. A timestamp-capable endpoint may submit
  ahead within bounded lookahead (Core MIDI host time); immediate endpoints use precise
  waits until due on their output owner. Potentially blocking driver calls are off graph
  execution, including for forwarded endpoints. Report late handoffs and actual arrivals
  separately; never hide lateness by moving due time. A driver that cannot cancel already
  submitted starts must have a bounded in-flight horizon and ordered terminal releases on
  the old lease before replacement starts can conflict. Measure this, including stop/rebind.
  Preserve channel-event offsets to the sink. Explicitly test bounded SysEx where the
  destination supports it (including plugin → hardware); the old external source route
  dropped it. If unsupported, diagnose it, not silent truncation or delivery as channel data.
  An earlier newly enqueued deadline re-arms the wait; tie order is stable even across
  a mix of scheduled and immediate sources feeding one endpoint.
- **No audio device**: run the block-dependent event subgraph and publication boundaries on
  absolute monotonic deadlines from a fixed anchor, at the negotiated engine rate/quantum,
  using the deadline-wait approach of Playback, not a 1 ms polling loop. Bound catch-up:
  skip missed intervals with a discontinuity/release protocol, not a burst of stale starts.
  Transfer the block driver at a fenced boundary on attach/detach, re-anchor from the last
  consumed interval and do not double-process frames or send twice. A new incompatible rate
  or block shape needs preparation before use. The event executor and its independent thru
  deadlines work with either driver. Neither driver owns a second transport. No-audio mode
  makes no promise to synthesize an audio input or output.
- **Bounded failure**: size queues, payload pools, fan-out, merge/drain quotas, ledgers and
  worker budgets off-thread. Reserve release capacity; shed new note-ons before releases
  and don't count or propagate an unaccepted start. If a release cannot queue (including
  a sustain-up), latch a reserved, out-of-band release obligation on the affected binding.
  Stop accepting starts there until the owner invalidates stale queued starts, emits
  counted note-offs and pedal-up/reset as appropriate, and acknowledges that work in
  bounded chunks. Release state cannot depend on space in the saturated normal queue. A
  forwarded-output close cannot acknowledge while a final-release obligation is outstanding
  or a release was dropped from the outbound path; reserve capacity and drain the obligation
  before `OutputClosed` is eligible.
  Reserve/validate ledger capacity before accepting an additional start. Track delivery at
  the destination as well as at sources, including generated notes and overlapping sends;
  never clear a ledger merely because the input queue was dropped. On a lost endpoint, no
  physical release can be promised: cancel stale data, diagnose it and reset the channel
  state on a reachable replacement before admitting new starts. Worker timeout, event
  buffer overflow, clock discontinuity and rebind use this same safety path. Keep all
  counts observable off-thread. Collect shares a bounded budget per block (see 0056);
  timeouts and pipeline fallback are explicit and reprepare compensation as needed.
- **Remove `AudioGraphRealizer.DelayEventsOneBlock` from the migrated engine.** It is a
  code-only switch at the base, not stored or part of either wire contract. It adds
  `_blockFrames` to each `ConnectEvents` dependency and holds the source output by one block,
  including fan-out from that producer. Do **not** turn it into a graph edge option.
  Same-block delivery remains the default for an in-block dependency; actual worker
  pipelining and measured device/compensation delays remain explicit. No delay option is
  implied for feedback. Leave frozen in-process code alone until P3c. A future block-delay
  feature needs an ADR and timing evidence, not this switch.

### G1: arrangement sources, discontinuities, export and display

**Prepare, don't perform.** Plan time still validates routes, expands clip passes/trims,
computes tempo and scheduled automation data, resolves bindings, precomputes source chase
indexes and constructs an immutable topology. It does not run device DSP, a built-in note
processor or `RenderEvents` for engine playback after P2e. “Raw” means clip/track events before
device processing, not raw MIDI bytes instead of the Domain model. Keep note durations, event
identities, source ordering, clip loop truncation/automation semantics and the existing
connection channel-override rules. Hardware setup/voice selection and hardware parameter
maps are prepared at their owning route/device boundaries; keep ordered multi-message
transactions and whole-value chase. Device automation stays sample/tick-timed control data,
not a stream of MIDI device-parameter events.

**Ordering.** Keep ADR 0003's canonical `(tick, EventPhase, stable source order, sequence)`
at arrangement sources and for equal-time merges of canonical arrangement inputs, including
events from distinct ticks quantized into one frame. Live ingress uses arrival order with
stable source/sequence tie breaks, not a global re-sort that changes the order of a live
gesture. Equal-due merges have a fixed input order; preserve the order of each already
ordered stream and a plugin's emission order at equal offsets. Boundary releases precede
chased state and starts; an injected state value must not overwrite one set by an event at
the target tick. Input provenance and transport/binding epochs travel with queued work.
Do not infer a one-to-one correspondence between plugin input and output, invent historical
plugin ticks/IDs, or reorder its output by an arrangement event's phase. The regression
contract is reproducible sources and built-in processing; a third-party plugin can be
stateful, random or block-size dependent.

**Seek and loop at sources.** On a reposition (including an in-block arrangement loop
wrap), fence the old playback epoch, release what belongs to it, reset source/cursor and
automation state, then inject chase at the target boundary. Chase the effective
bank/program, supported controllers (including sustain state where valid), bend and
pressure from before the target; on wrap restore differences/resettable values per 0020,
without replaying work set exactly at the target. Preserve mapped hardware parameter chase;
do not replay arbitrary historical SysEx or untracked RPN/NRPN. For notes, re-emit
source notes whose arranged intervals strictly contain the new position, with remaining
duration and releases, not notes ending there or starting there (the latter use the
normal cursor). Merge synthetic note-ons into the target's note-on phase, after boundary
releases and state changes (including normal state changes at the target). Identify an
arranged note by source and occurrence as well as content ID so repeats cannot clear
another occurrence's ledger entry. In particular, never restore a tail clipped at a clip-pass boundary
([0039](0039-arranger-and-clip-loops.md)). Compute/index this from arranged source intervals
off-path; do not scan from song start on a live thread. Split a block's source work at the
actual wrap offset: never quantize the boundary or its chase to the next block. A worker
exchange with one transport state per submission uses sub-blocks at the wrap; a future
offset-aware exchange may carry the transition within a submission. Sub-blocks share the
owning executor's existing bounded budget: the parent callback's collect budget for
block-owned work, or the event executor's deadline budget for event-owned work.
Test that a tempo-aware worker sees old transport
before an in-block wrap and relocated position and tempo with the chased events after it.
Validate the worst admitted boundary workload and use the bounded release path if the admitted
budget is exceeded at runtime. Chase passes through the runtime chain, not directly to
eventual destinations. This deliberately changes legacy mid-note
seek/transport-wrap behavior for notes spanning the target; capture it in separate
discontinuity fixtures rather than silently rebaselining the #211 steady-state goldens.
Stop releases arrangement notes without retrigger; a continuous tempo edit retimes unsent
events and pending deadlines without re-triggering already sounding notes, or uses the same
fenced relocation if continuity cannot be preserved. Route change releases removed
deliveries on the old binding, not via whatever tap now owns the track.

**Shared state on seek.** Built-ins get an explicit transport discontinuity and reconcile
their held inputs; use the existing live processors as the implementation and keep
CsCheck equivalence tests until the plan-time copies go. No offline prefix replay, state
reload, or second copy of a plugin MIDI effect to simulate its past. Keep the live worker
instance, give it the relocated transport and ordered releases/chased inputs at the
boundary, and invalidate pending old-epoch work. Its phase, randomized output and internal
history need not match a linear render: the host cannot reconstruct or rewind them.

**Trust the plugin on seek (owner decision, 2026-12-06).** At a plugin stage that merges live
and playback input, a seek, loop wrap or stop sends that stage releases for its old-epoch
playback inputs and the transport change; live inputs still held stay held. The host does
not sweep the plugin's output or retrigger held live notes, so live playing continues
uninterrupted through a well-behaved plugin. A plugin that keeps sounding a released input
can leave a stuck note; Panic clears it. The host still tracks the notes each stage actually
emitted. Forced cleanup of a stage's output applies only when that stage fails (crash,
timeout or event overflow), is removed or replaced, or on Panic, never as routine seek
handling. Recovery may restore still-held live inputs only after the stage is ready
and only if Panic has not invalidated those inputs. Test Panic with a held key and queued
output: neither may restart the sound. Also test that a live note held through a seek or
loop wrap continues without retrigger, that the old
playback notes are released at the plugin input, and that the failure path leaves no stuck
notes.

**Export.** Realize the same graph, source/chase rules, automation and compensation against
a frozen project/parameter/state snapshot, with independent node state, worker instances,
leases, buffers and a virtual clock. No live inputs, live endpoint leases or live plugin
state are consumed or mutated by export. Run faster than real time where supported, otherwise
pace in real time with those same isolated instances. Compare deterministic output with a
real-time render at the same rate, block/transport settings and source inputs; no promise of
reproducing an interactive performance or a nondeterministic plugin. Physical returns
cannot be synthesized offline; render captured returns where available, or explicitly
require a later real-time hardware render/capture policy with exclusive ownership. Do not
send to a live rig or silently omit hardware from a supposedly faithful export.
This is graph rendering, not a change to the Standard MIDI File interchange contract.

**Note activity.** Actual events on the junction's event wire update bounded counters
(including generated notes and releases); audio metering observes the audio wire.
Generation/release transitions clear stale counts. Publish sampled best-effort telemetry
off-thread, filtered to watched wires as appropriate. No backpressure or effect on delivery.
P2d [#197](https://github.com/djflan/Bluestone/issues/197) owns the display cutover;
`SignalGraphResult.NoteActivity` and track-wide held-key approximations are not the engine's
runtime truth. The frozen host keeps its legacy observations until retirement.

### Compensation and monitoring policy

Prepare a latency plan from input/output dependencies, separate main/sidechain fan-in,
plugin intrinsic and pipeline latency, audio delays, external send/return calibration and
transport lead. Per-tap delays align arrivals at sums; retained compatible delay state
transfers at commit. Align external MIDI by due time against the same heard-time mapping,
not by delaying a live producer or counting its hardware round trip twice. Recording
placement uses input timestamps and separate calibration, not the selected monitoring mode.
Live audio and MIDI, existing route/tap boundaries and compensation groups must be
distinguishable **before** summing. Once audio is mixed or a nonlinear shared plugin has
processed it, labels cannot independently advance/retard those components.

The description must express these [#147](https://github.com/djflan/Bluestone/issues/147)
policies without approving a new user setting or default:

| Policy | Graph expression and boundary |
| --- | --- |
| Full compensation | Align all applicable paths including sends, returns and sidechains; retain the existing monitoring-off default. |
| Keep plugins active; reduce monitor compensation | Keep the topology and specify monitor scope, per-path compensation eligibility and where playback must still align. After an inseparable mix, explicitly report the monitored material/return that cannot align rather than decompensating unrelated playback. |
| Selectively reduce plugin latency | Prepare explicit low-latency plugin configurations where supported or temporary bypass for selected processors; recalculate latency and port routing. Define state/restore at swap; don't restart or bypass secretly. |
| Bypass plugins and sends for monitoring | Prepare a scoped monitor tap/path around the chosen processors and sends, retaining the normal playback graph where paths are separable. Hardware direct monitoring, preventing doubled monitoring, and recording the input are separate capabilities; do not infer hardware control from such a path. |

Keep desired settings separate from the effective scoped overrides. Report affected tracks,
buses, Master, sends/returns and sidechains and restore their original settings on exit or
failure. A mode requiring duplicate processing of a shared stateful device or a change to
unaffected playback needs its own product decision; the graph doesn't silently solve the
mixed-Master/unequal dry-wet limitation. Test impulse alignment, reported latency, transitions
and restoration for each topology when #147 is implemented, and verify hardware separately.

### Migration inventory: `SetRoute` (engine protocol 15)

Sources of record: `Bluestone.Engine.Protocol/EngineMidiMessages.cs` and `EngineChannel.Midi.cs`,
`Bluestone.Application/Engine/EnginePlayback.cs` (`RemoteRoute.Spec`), and
`Bluestone.Engine/{MidiEngine,EngineRoute}.cs` under `src/dotnet/`. “Map” below is a semantic
translation, not a proposal to retain the old message forever.

| Wire field / implicit state | Replacement in the graph |
| --- | --- |
| `Route` | Transient nonnegative handle for replacement/removal and `RouteInput`; transition lookup only. A fragment derives stable IDs from actual stage instances, junction and connection IDs, not handle or ordinal. Apply removal by snapshot replacement and generation-scoped retirement. |
| `Track` | Track input wire/source subscription and thru selection/grouping for non-`Source` routes; not device identity. The pinned producer sends the default track (`Guid.Empty`) for source routes; recover their ownership from the project and `Source` identity, and exclude them from track ingress by `Source` presence. The pinned receiver indexes all non-`Source` routes for a track in ascending route-handle order. Preserve nearest-first selection, first path to the same instrument and stable tie ordering during migration. |
| `Output` | `>=0` is an open-output handle to resolve to a leased MIDI sink (including forwarded/scheduled capabilities from `OpenOutput`), `-1` is the instrument sentinel; no separate owner per route. Unbound targets are diagnosed, not silently sent elsewhere. |
| `Instrument` | Presence bit plus device GUID when `Output=-1`, mutually exclusive with an output handle. Tap the target's event input port on its existing plugin node, never a second plugin instance. |
| `Source` | Presence bit plus producer device GUID, independent of target. If present, tap the event junction immediately after that plugin (even if its audio is unheard), not the track input; processor stages are downstream of that tap. Missing producer is silent and releases prior delivery. |
| `Ppqn` | Positive plan resolution (`1..0x7fff` on this codec) into project tempo and event-stage clock context, not wall-time ticks. Incompatible candidate resolution is not quietly substituted. |
| `Stages` | Ordered, counted stage array (can be empty); lower stages at their original junctions into processor nodes or tap transforms. Common prefixes refer to the same node, not duplicated stage state. The legacy built-in carries a definition ID only; recover project device IDs at the producer/compiler, not by treating same-definition stages as one device. |
| Built-in `RouteStageSpec.Device`, `Parameters` | Nonempty definition ID, no other stage discriminator. Counted `RouteParameter.Id` and `Value` are unsigned IDs and stored `ControlValue` bits; use definition defaults for absent parameters and definition `Handles`; apply timed changes on control lanes. Unknown live processor passes through with a problem. Parameters are consumed for this shape only. |
| Forced `Channel` | Empty `Device`, `Channel=0..15`, no plugin/map; `-1` means no force. Tap transform for channel-bearing notes/controllers/programs, not a device or a rewrite of non-channel data. |
| Ordinary `Map` | Empty `Device`, `Channel=-1`, no plugin, present map, `Handles=0`. Presence distinguishes empty/default from 16 entries; indexed by incoming channel, `0..15` maps and `-1` drops; channel-less data passes. Apply in stage/tap order. |
| Silent substitute `Map` + `Handles` | Same shape but nonzero mask (producer writes an all-`-1` table). The mask, not the table, governs this stage: silent device for `Handles & EventClass.Transmitted`, including SysEx, with unhandled classes bypassing. Do not translate it as a channel filter. |
| `Plugin` + `Handles` | Presence bit selects a worker-backed event processor with no channel/map/definition discriminator. `Handles=0` means all transmitted classes for this shape; otherwise intersect with `Transmitted` (Notes, Controllers, Programs, SystemExclusive; not Meta). Other classes go around the processor. No exchange/non-running means silent handled output and release, not the old comment's pass-through; only explicit bypass passes handled input. No plugin-specific semantics for `Handles` on built-in or forced channel shapes. |
| `PluginStageSpec.Device`, `Name`, `ExchangePath`, `Generation` | Device GUID is node identity, display name is diagnostic; optional path (usable exchange needs an absolute path) and generation identify the leased data plane. Null path is unavailable, not a new worker identity. |
| `SampleRate`, `MaxFrames`, `InputChannels`, `OutputChannels`, `SlotCount`, `EventCapacity`, `ParameterCapacity` | Plugin node processing format and leased exchange shape/capacities; node port capability is resolved separately. No sidechain field in this route shape. Validate before activation. |
| `PipelineDepth`, `CollectWait`, `LatencyFrames` | Requested exchange pipeline, bounded collect budget (TimeSpan ticks, not song ticks), and intrinsic plugin latency in frames. Pinned producer requests depth 1; `MidiEngine.Effect` derives reported latency with pipeline frames added. Account for these once in scheduling/PDC, not on every route through the node. |

The codec accepts exactly one discriminator (`Device`, `Channel`, `Plugin`, present `Map`).
There is no explicit route-time cursor, stage instance ID for built-ins, absolute due time
or event offset in `SetRoute`. `RouteInput` carries the route handle, monotonic arrival
timestamp in `TimeSpan` ticks and channel message bytes; `SetThru` selects the input wire,
`SetInputs` binds hardware sources, `RemoveRoute` retires a binding, and `Panic` is control.
At the base, external thru pumps immediately on receipt and again from the 1 ms live pump.
The route-local fractional tick cursor advances at tempo × PPQN / 60 (playhead tempo when
stopped); external plugin stages take blocks of at most 64 frames at the first plugin's
rate, nominally 48 kHz without a plugin, and may run one block early on arrival. For plugin
targets the callback supplies rate, frames and transport; track ingress is placed at
block start, generated/plugin-source events can retain offsets, and the meter uses input
timestamp plus the modeled downstream latency. On the external source route the legacy
pump loses offsets and drops SysEx. External plugin transport at the base follows song
frames while playing and the route's own pumped frame count while stopped. The replacement
uses a shared nonnegative song coordinate plus a separate monotonic processing cursor, explicit block
and input context, prepared latency, and due times as above, not those incidental pump
delays. Preserve feedback suppression and held-note release to original destinations;
never infer capture time from the new output deadline.

### Migration inventory: `AudioGraphImage`

Sources of record: `Bluestone.Audio/{AudioGraphImage,AudioGraphDescription,AudioGraphRealizer,AudioGraph}.cs`,
`Bluestone.Audio/Plugins/PluginSchedule.cs`, `Bluestone.Application/Audio/ProjectAudioGraph.cs`
and `Bluestone.Engine/AudioHost.cs`. The implementation's `Version` is **7** at the base
(the layout comment still says 6). Fields listed here map to the proposed description or
control plane; this is not a new binary schema.

| Record / fields (all 13 sections and header) | Replacement |
| --- | --- |
| Header: `BSGR`, version, 13 count/offset pairs, 144 bytes, 8-byte aligned sections; `MasterGainDecibels`, `MasterPan`, `MasterMuted` | Framing/version/bounds metadata checked off-thread; never graph nodes. Master gain in dB, pan and mute (`0/1`) are Master strip control values, not input bus controls. |
| 0 Nodes: `Key`, `Kind`, `Name`, `FirstRegion/RegionCount`, `FirstEvent/EventCount`, `FirstParameter/ParameterCount`, `Link`, `Gain` | Stable node identity, kind and diagnostic name; slices attach data, not extra edges. `Clips` is an audio source with regions, `Plugin` owns a single leased processor with typed ports and scheduled inputs, `Gain` is audio gain (linear multiplier, e.g. a receiver path). `Link=-1` means no link. Unused payload fields for a kind have no execution semantics. |
| 1 Clip regions: `Path`, `SongStartFrame`, `SongEndFrame`, `SourceSecondsAtStart`, `LoopStartSeconds`, `LoopLengthSeconds`, `Gain`, `FadeInFrames`, `FadeOutFrames`, `EqualPower`, `Padding` | Audio source configuration and stream lease, song interval, source trim and optional fixed source-time loop (NaN sentinel for absent values), linear gain and frame-based envelope with equal-power flag. Padding is not data. Preserve no time-stretch, existing resampling and clip-boundary rules. |
| 2 Plugin events: `Frame`, `SampleOffset`, `Kind`, `Channel`, `Data1`, `Data2`, `SysExOffset`, `SysExLength` | Legacy pre-rendered event schedule inputs move to source events and runtime wires in P2e. In the image, `Frame` is the song frame; the serialized `SampleOffset` is reconstructed by the reader but ignored by `ScheduledEvent` when placed into a block. In runtime plugin output, actual block offset does matter. Kinds: NoteOff, NoteOn, PolyPressure, ControlChange, ProgramChange, ChannelPressure, PitchBend (two 7-bit data values) and SystemExclusive (bounded byte slice). Preserve order/payload for each valid kind; no event ID is encoded here. |
| 3 Plugin parameters: `Frame`, `Value`, `Parameter`, `Padding` | Song-frame control lane for the addressed plugin parameter, with normalized value and no MIDI delivery semantics. Padding ignored. Keep direct parameter control when per-node playback event schedules go away. |
| 4 Strips: `Key`, `GainDecibels`, `Pan`, `Muted`, `Soloed`, `FirstAutomation`, `AutomationCount` | Track-owned strip with pre/post-fader ports, persisted controls, separate meter state, and an automation data slice. Preserve mute and solo reachability, including through buses/Master and sends. |
| 5 Steps: `Kind`, `A`, `B`, `Level`, `PreFader` | Order and local node/strip indices encode topology operations; lower all kinds as below, validating references. Ignore fields unused by a kind; never use indices as stable run-time IDs. |
| 6 `Retained` GUIDs | Current keep-alive hints (sorted on write); translate to resource identity/retention policy for clip streams and plugins, including any explicit warm reservation, not implied nodes or taps. Snapshot leases and retire fences, not this set alone, determine safety of reclamation. |
| 7 Strings: `Offset`, `Length`; 8 byte pool | UTF-8 names and paths in checked slices (diagnostics or resource locators); the same byte pool also contains SysEx bytes, not strings. Retain only the referenced data, with storage lifetime at least as long as queued users require. |
| 9 Links: `Path`, `Generation`, `MaxFrames`, `InputChannels`, `OutputChannels`, `SidechainChannels`, `SlotCount`, `EventCapacity`, `ParameterCapacity` | Exchange locator (`Path=-1` means no plane), exact generation and exchange shape for the plugin lease. Sidechain capacity is distinct from main inputs. Sample rate and render quantum are conveyed by the graph load envelope, not per link. No plane/failed attach takes the defined missing-instance path. |
| 9 Links (continued): `PipelineDepth`, `CollectWaitTicks`, `LatencyFrames`, `Bypass` | Plugin processing configuration, bounded collect budget, **reported** latency including pipeline (unlike `PluginStageSpec.LatencyFrames`), and `0/1` audio `BypassOnFailure` policy, not an instruction to forward failed replacement events. Explicit project bypass is a different control decision. |
| 10 Meter points: `Key`, `FirstNode`, `NodeCount`, `IncludesMasterBus`, `Reserved`; 11 meter node indices | Watched observational taps by junction identity; sum distinct referenced node audio as it is, without adding compensating delay. `IncludesMasterBus` selects the summed Master input before click and Master fader, with no node members. Empty ordinary sums stay empty; reserved field has no semantics. Meter control/watch requests are not topology edits. |
| 12 Automation: `Frame`, `Value`, `Strip`, `Kind`, `Linear`, `Padding` | Sample-timed gain (`Kind=0`, dB) or pan (`Kind=1`, normalized pan), step versus linear interpolation, sorted per lane; strip index or `-1` for trailing Master entries. Control lanes hold the first value before the first breakpoint and relocate their cursor on seek/wrap. Padding ignored. |

The writer emits 0/1 flags; the pinned reader treats several as nonzero booleans (`Muted`,
`Soloed`, `EqualPower`, `PreFader`, `IncludesMasterBus`), and explicitly validates 0/1 for
Master mute, automation linear and plugin failure bypass. Alignment, zero fill and
reserved/padding words do not add graph behavior. Invalid images are rejected during prepare.

| `DescribedStepKind` | Mapping (`A`, `B`, `Level`, `PreFader` only where used) |
| --- | --- |
| `AddNode` | Instantiate/reference node `A` once; sequential introduction is a format rule, not node identity. |
| `Connect` | Audio output `A` wire tapped at node `B` main audio input. |
| `ConnectSidechain` | Audio output `A` tapped at node `B` sidechain input, mixed/aligned separately. |
| `ConnectEvents` | Event output `A` tapped at `B` event input, imposing source-before-target order. At the base this step is only an order/latency dependency; delivery comes from the paired live route. `Level` is a nonnegative integral frame count, **not dB**. `ProjectAudioGraph.ConnectEventSources` uses it to account for intermediate plugin MIDI effects; lower those as real nodes and count their latency once. Compensation delays use typed frame metadata. |
| `WireEvents` (image 8, P2b-1) | Event output `A` delivered to `B`'s event input in the same block, at each event's frame; `A` renders first and its latency is compensated at `B`. `B` is a plugin or an `EventDevice` node (a built-in live device, a connection's channel map, or a silent stand-in for a plugin effect that cannot run). The engine-mode describer lowers every way from a run-time source to a plugin instrument into these wires and nodes; `ConnectEvents` remains the in-process host's order-only form. |
| `Monitor` | `A` marks a node/path for low-latency monitor compensation policy. It neither opens an input nor creates a display tap. |
| `ConnectToStrip` | Output of node `A` tapped at strip `B`'s summed input. |
| `ConnectToMaster` | Output of node `A` tapped at the Master input bus. |
| `RouteStrip` | Strip `A` post-fader output tap to strip `B` input. |
| `RouteStripToNode` | Strip `A` post-fader output tap to node `B` (e.g. another chain entry). |
| `RouteStripToMaster` | Strip `A` post-fader output tap to Master input bus. |
| `UnrouteStrip` | Strip `A` has no ordinary output: explicitly suppress the builder's implicit Master route; independent sends still exist. Otherwise an unset ordinary output takes the legacy default when translating the old image. |
| `SendStrip` | Tap from strip `A` pre/post-fader according to `PreFader`, `Level` in dB, into strip `B`. |
| `SendStripToNode` | Same tap and controls, to node `B` input instead. |

**Envelope and Delta.** `LoadAudioGraph(GraphId, Path, SampleRate, BlockFrames)` supplies
candidate generation, file locator and render shape; `AudioGraphLoaded(GraphId, Applied,
LatencyFrames, Problems)` reports the load result and file-release boundary, not a lease.
Infer neither a patch nor a block delay from these fields. There is **no serialized `Delta`
field, flag, section or delta-load command** in `AudioGraphImage` v7 or this load envelope
at the pinned base: the application writes full images. Legacy diffs (e.g. retaining equal
schedules, changing an envelope or reusing a plugin/strip) arise in realization. Such
deltas belong to prepare-time comparison and generation-scoped control/state transfer,
not topology. If future incremental control updates are required, validate against an
explicit base generation and realize the same atomic snapshot, not an in-place live edit.
Transport `Nudge.Amount` is a different signed time delta: it re-anchors time and is not an
image element. `DelayEventsOneBlock` is also not serialized. Metronome control is separate
from the image; lower the click to an explicit source preserving its current Master input
placement and exclusion from the pre-click bus meter.

## Consequences

P0 lands decision and baseline evidence only; no production or prototype change, no user
interface change, no protocol or project-format change. Later migration phases version the
engine protocol/image as needed (P2e explicitly bumps engine protocol). Preserve saved
project meaning and existing migrations; this does not by itself require a plugin protocol
bump, though retiring legacy `RenderEvents` from the worker, after the last frozen caller,
requires a separately versioned removal if the wire contract changes. Reject incompatible
engine peers/images at the version boundary, not with a speculative second schema/runtime.

### Phase gates and cutover

| Phase | Exit condition before dependent work |
| --- | --- |
| P0 #209 | Accepted ADR and recorded native macOS software baselines with explicit coverage gaps. P0 evidence feeds Slice 0, not a cutover claim. |
| P1a #207 → P1b #210 | Plugin then output leases; race-test prepare/abort/supersession, concurrent cleanup, old generation release and Panic. Salvage #198's output-lifetime tests/intent only; do not merge or cherry-pick its branch. |
| P2a #211 | Freeze current-engine frame/tick goldens on stabilized code: arrangement, live built-ins, thru, plugin source via MIDI effect, receiver, held-note route change, Panic. Check audio at plugin inputs/outputs as applicable and count releases. |
| P2b-1 #212 | Lower plugin-source routes to graph wires with exact in-block offsets, cycle rejection and release/capacity behavior; extend 0056's serial source → instrument probe with zero steady-state misses and a **shared** 60%-of-period collect bound, including a stalled worker. **G4** unblocks Slice 2 audio-input ports only after this phase and its predecessors. |
| P2b-2 #213 → P2b-3 #214 | Move live keyboard/audition and MIDI sources to plugin instruments (MIDI effects at depth 1), then live/external source branches to the due-time MIDI sink and no-audio block clock; test forwarded and MIDI input, audio on/off/handoff and unchanged timing/compensation. Arrangement external MIDI remains on legacy Playback until P2e. |
| P2c #215 | Delete engine `EngineRoute`, route tables, their wire commands and registry ownership; demonstrate parity, timing, restart and Panic without those tables. Don't remove Application's frozen host finder. |
| P2e #219 → P2d #197 | Cut arrangement and export to runtime; prove shared state, exact applicable built-in goldens, lifecycle, deterministic offline/live equivalence and dense-load timing. Deliver the display cutover on actual wires, not compiled note ranges. |
| P3a #216 → P3b #217 → P3c #218 | Investigate Windows latency, clear Windows default prerequisites (#155 and the timing floor), then retire the in-process path and switch Linux; no Linux timing claim. |

Keep `BLUESTONE_ENGINE=0` operational and frozen (bug fixes only) through P3c. Keep
`LiveRoutePlan.FindAll` the **single live route finder for both hosts** during coexistence:
lower its results at plan/description time, preserving `FindFrom`'s distinct plugin-source
starting point, not by walking routes again on ingress or introducing a second live finder.
Use original identity and connections to merge its fragments and remove duplicated resource
ownership. Replacing per-route plugin claims by one shared node is a tested migration,
not license to silently change nearest-first reachability. The legacy playback, note
display and worker-render paths survive only where still used by the frozen host.

**P2e planning estimate: 4–5 weeks elapsed, 16–22 engineer-days aggregate**, after P2b-2
and P2b-3, with P2c table retirement first in the integration sequence. Split into
reviewable landings that keep `main` working and switch ownership once, not two paths
sending the same music:

1. **4–5 engineer-days**: raw clip/control sources, generation-aware cursors and indexed
   chase; source/transport fixtures, count-in, tempo and loop boundary tests.
2. **7–10 engineer-days**: engine protocol and playback cutover, one shared built-in/plugin
   instance, external due times, compensation integration, same-pitch/held-note/seek parity
   and release/restart tests. Keep the frozen host unchanged.
3. **5–7 engineer-days**: isolated offline realization/export parity, final engine-only
   plan-time bypass/cleanup and dense-load NativeAOT evidence. Start offline parity fixture
   work once source/image contracts are pinned; do not declare export complete before cutover.

This narrows the rough 3–5 weeks upward: shared-state discontinuities and external timing
need sequential integration and real-time evidence, even with leases, clocks and goldens
already delivered. Estimate excludes P1/P2b/P2c, P2d display, #147 policy rollout, #177
hardware capture design, P3 Windows research and physical-gear scheduling. If chase
semantics, plugin collect budgets or hardware dispatch invalidate the assumed contracts,
stop at that gate and re-estimate, not broaden the PR.

### Evidence and unresolved risks

- Each phase states acceptance and estimate before implementation, stops at 1.5× estimate,
  fixes only defects it caused, and runs at most two review rounds before shipping or asking
  the owner. Common floor: Release NativeAOT publish with no trim/AOT warnings,
  `--check-allocations` reporting **0 bytes** on changed real-time paths after warm-up,
  no contended locks, blocking I/O, logging or unbounded waits, and bounded enqueue, drain,
  collect and release. Include adversarial overload, stale work, replace/unplug, worker
  failure and concurrent snapshot/clock changes in the gates.
- Use ADR 0043: 48 kHz, **actual** 128 frames, repeated quiet-host 60 s runs under
  `none`/`app`/`edit` (engine paths take `app` isolated, ADR 0043), median/p99.9/max; MIDI and live added ≤2 ms at p99.9 and max,
  audio render max within period and zero xruns, missing callbacks or underruns. Report
  immediate dispatch, timestamped arrivals, thru and input-to-heard separately. Test
  `--audio-loopback --engine` model agreement within 0.5 ms with software loopback and
  report physical loopback separately when available. A model or software loopback is
  not physical verification, and a missed baseline is not a new target.
- P0's evidence is limited to native macOS no-gear runs. The
  [baseline record](https://github.com/djflan/Bluestone/issues/209#issuecomment-7469949915)
  has the machine, commands, granted buffer and measured misses. P0 did not open BlackHole
  and lacked the model-error metric; graph swap time is not instrumented. P2b-2 (#213)
  now measures both engine live-input paths and software-loopback model agreement on
  macOS; its issue records the 48 kHz/128-frame matrix and M1 physical-hardware deferral.
  P2b-3 needs engine MIDI loopback/due-time and audio on/off evidence
  (`--midi-loopback` has no `--engine` at base). P3a needs native Windows live tails
  with physical MIDI and audio loopback; P3b repeats those and requires native engine audio,
  MIDI handoff, arrival and thru evidence (`--jitter --engine` is forwarded off macOS).
  Recheck applicable gates for dense playback in P2e. P1a needs independent prepare,
  commit and reclaim timing, not allocation
  checks as a proxy. P2e needs the engine loopback metric and measured render tails
  and callback counts. Physical hardware/loopback and Windows are not verified in this
  proposal, and Tier 2 remains unverified by decision.
- **Accepted and open risks:** the owner accepted that a misbehaving plugin may leave a stuck
  note after a seek until Panic (trust the plugin, above). Still open: audible source-note
  chase on seek/loop; sizing and proving bounded release and deadline delivery including already
  timestamped sends; safe clock/owner handoff and same-block collect at dense fan-out;
  where compensation stops being independently expressible after a mix; hardware capture
  and real-time export limitations. These require evidence or an explicit future policy,
  not a change of latency target or a hidden fallback.

## Amendment (2026-12-13): execution, sequencing and parameter ports

Owner decisions for [#208](https://github.com/djflan/Bluestone/issues/208), 2026-12-13. Where
this section conflicts with "Phase gates and cutover" or "Evidence and unresolved risks" above,
this section wins. It does not change G1–G4, the runtime model, prepare/commit/reclaim, time
and dispatch, or the targets in [0043](0043-timing-targets-and-measurement.md). P2e.1–P2e.3
are the three P2e landings listed above.

- **Integration branch and milestones.** Stories branch from and merge into
  `epic/208-single-engine-graph`. A story keeps the epic branch working (builds, tests,
  real-time floor, documented limitations), not `main`. The epic merges to `main` only at
  milestones: **M1** after P2c #215 (route tables removed; live, thru, external and
  plugin-source paths in the graph) and **M2** after P2e.3 #219 (playback and export through
  the graph). The epic branch is then retired; P2d #197 and P3a/P3b/P3c #216–#218 target
  `main`. Where earlier text says P2e landings or a phase keep `main` working, they keep the
  epic branch working; milestones keep `main` working. A milestone gate is full CI, the 0043
  matrix against the P2a baseline, one consolidated physical hardware session, a milestone
  review and owner approval.
- **P1b is folded.** P1b #210's software close/acknowledgement lifecycle landed with P1a (PR
  #223). Sink-owned output leases, isolation of potentially blocking WinMM/ALSA calls from
  graph execution, and endpoint timing move to P2b-3 #214; physical validation moves to the
  M1 hardware session.
- **Routes are removed incrementally.** Each P2b story removes the engine route code for the
  route kind it moves into the graph in the same change: no dormant fallback and no
  route-to-graph handoff for that kind. P2c then removes the residual route tables, the
  `SetRoute`/`RemoveRoute`/`RouteInput` wire commands, the registry's route side and
  route-coupled tests. `LiveRoutePlan.FindAll` stays the single live route finder for both
  hosts, and the frozen in-process path is unchanged.
- **Stalled-worker retirement.** [#225](https://github.com/djflan/Bluestone/issues/225)
  (bounded retirement when a plugin DSP worker stalls) is resolved on the permanent graph
  retirement path in P2b-1 #212, before M1. Route-side retirement is not hardened further.
  Implemented: a retired plugin node's release job fails after 500 ms of blocks without the
  worker completing its release block, or at once on a release `PluginError`. It marks that
  exchange faulted, so no successor plays on it, and the engine reports an `EngineProblem`.
  Recovery is not automatic: the plugin stays silent until its worker is restarted, and notes
  it held may still sound inside it.
- **P2b-1 event wires (#212).** Each wire's consumer keeps a per-wire ledger of the notes and
  pedals it delivered. When the wire goes (removed, rebound to another node object, or refused
  for closing a loop) the consumer releases them first; a release that does not fit latches a
  release of everything the wire holds, and new note-ons are shed before releases without
  reordering what is delivered. This covers input-capacity overflow only: a release carried by a
  block the consumer's worker withdraws is lost like any other input of that block until
  [#236](https://github.com/djflan/Bluestone/issues/236) (an M1 gate). Wires are identified by
  their two node objects, not by route handles. P2b-2 moves live input through plugin MIDI
  effects into the graph; a live route to an external MIDI output remains until P2b-3.
- **Evidence policy.** The full 0043 matrix runs in P2a (the single pre-cutover baseline), in
  stories whose deliverable is a timing path (P2b-2, P2b-3, P2e.2, P2e.3) and at milestone
  gates. Other stories run the allocation check (**0 bytes**) and the targeted probe for the
  path they change. The real-time floor stays mandatory in every story. Physical validation
  is consolidated: macOS at M1, a playback rerun at M2, Windows at P3a and P3b. This
  supersedes the per-phase hardware rows above (for example P1b, P2b-2 and P2b-3) where they
  conflict.
- **P3a follows M1.** P3a #216 attribution and fix happen after M1 is on `main` and target
  the event executor and WASAPI path, not the legacy 1 ms route pump that P2b-3 removes.
- **Audio-input clocking is decided first.** Before P2b-3 starts, a separate ADR decides the
  audio-input clocking and drift model: duplex versus separate input stream, which clock owns
  the block once capture exists, drift and resampling, device loss, and capture timestamps.
  P2b-3's block driver and no-audio clock honor it. Implementing capture remains Slice 2
  [#172](https://github.com/djflan/Bluestone/issues/172), after M1. This refines G4's "audio
  input lands once" without changing it. Decided in
  [0058](0058-audio-input-clocking-and-drift.md).
- **Parameter input ports.** Graph nodes expose typed parameter input ports. Automation
  control lanes feed them: plugin parameters, strip gain and pan, and hardware parameter maps
  ([0031](0031-hardware-parameter-automation.md)) on the external instrument's send node,
  which keeps their ordered transactions and whole-value chase. Later, host-side MIDI
  learn/controller mapping and a modulation system feed the same ports through taps from
  event wires or modulation sources. Mapping an incoming MIDI controller to a parameter is a
  tap to a parameter port, not a MIDI stream to the device. P2e builds automation on these
  ports, not on a bespoke path. MIDI learn and modulation are not part of this program;
  modulation stays excluded per #208. Device automation stays sample/tick-timed control
  data, not a stream of MIDI device-parameter events.
- **Review and triage of migration stories.** A finding is **Blocking** (real-time safety,
  concurrency, ownership/lifetime, data loss, stuck notes, acceptance criteria), **Required**
  (introduced by the story and materially breaking its intended behavior or the next story's
  validation), **Deferred** (owned by a named later story, safe to defer, recorded with a
  deadline) or **Out of scope**. Reviewers are told the lifetime of the code under review
  (permanent, adaptable or transitional); transitional code receives only minimal
  correctness and safety fixes. The procedure is in
  [governance.md](../../.github/skills/team/references/governance.md).
