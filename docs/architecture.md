# Bluestone architecture

This document describes the architecture that exists: its boundaries, invariants, compromises, and dependency
rules. Product positioning belongs in [product-vision.md](product-vision.md); priorities belong in
[roadmap.md](roadmap.md); ordered delivery work belongs in the [Release 1.0 plan](https://github.com/djflan/Bluestone/issues/169).

Bluestone models music and musical intent. Tracks organize music, clips contain it (notes or audio),
devices process signals in chains, automation targets device, instrument, and audio-strip parameters,
and one list of connections routes signals to other tracks, shared racks, external instruments, and
the track-owned audio strips and Master.
An audio engine plays audio clips, plugin instruments and effects, and the mixer; third-party plugins
run in separate worker processes. On macOS by default, and elsewhere with `BLUESTONE_ENGINE=1`, MIDI
playback, endpoints, live input, audio, and the plugin data plane run in a separate engine process
(`Bluestone.Engine`, ADR 0044) that the application supervises; the application describes the work and
the engine performs it. MIDI 1.0, SysEx dialects, operating-system MIDI APIs, audio devices,
and plugin binaries sit at the edges. Future protocols such as MIDI 2.0/UMP must remain boundary concerns
rather than becoming the domain model. This page shows where things live and why. The
platform support tiers and verification criteria are maintained in
[platform-support.md](platform-support.md). The decisions behind this architecture are in
[docs/adr/](adr/), in particular ADRs
[0018](adr/0018-midi-protocol-layering.md), [0019](adr/0019-sysex-preservation-and-interpretation.md),
and [0020](adr/0020-hybrid-tracks-clips-and-automation.md) to
[0041](adr/0041-product-direction.md). Current implementation notes and frozen constraints are in
[engineering-handoff.md](engineering-handoff.md).

## Layers

```text
UI / Application         Bluestone.Desktop, Bluestone.Presentation, Bluestone.Application
       ↓
Project / Domain         Bluestone.Domain, Bluestone.Profiles
       ↓
Signal processing        Bluestone.Signal: device chains, the routing graph, live processors
       ↓
Playback (MIDI)          Bluestone.Playback: prepared plans, the real-time engine
       ↓
MIDI semantics           channel events (NoteEvent, ControllerEvent, ProgramEvent, …) and ControlValue
       ↓
Protocol encoding        Bluestone.Midi: Wire (MIDI 1.0 bytes), Files (SMF), SysEx (dialects)
       ↓
Platform transport       Bluestone.Midi.Endpoints contracts; Bluestone.Platform.CoreMidi / Windows / Alsa

Audio                    Bluestone.Audio: render graph, mixer strips, clips, plugin nodes;
                         device output in Rust (bluestone_audio, cpal)
Plugin hosting           Bluestone.Plugins (main process: workers, supervision, scanning)
                         Bluestone.PluginWorker (worker process; VST3 and CLAP through bluestone_plugin_host, Rust)
                         Bluestone.Plugins.Protocol (what both sides speak)
Engine process           Bluestone.Engine (NativeAOT; runs Playback, Audio, endpoints, and the plugin data plane
                         when enabled), Bluestone.Engine.Protocol (control channel to the application)
```

The MIDI layers depend downward. Audio and plugin hosting are beside them and know nothing of the
domain: `Bluestone.Application` turns a project into an audio graph (`ProjectAudioGraph`) and into
plugin requests (`PluginDeviceHost`).

These are conceptual boundaries, not one assembly each. A layer gets its own project only when that
buys something concrete: a dependency rule that must be enforced, an operating-system-specific
build, a separate process, or a framework that must stay out of testable code. Project persistence
lives in `Bluestone.Infrastructure` for the same reason: it may depend on the domain and nothing else.

### Projects and their references

Every project in `src/dotnet/Bluestone.slnx`, with its project references:

```text
Bluestone.Domain            (none)             sequence, tracks, roles, groups, clips, automation, events, time,
                                               MIDI values, devices and chains, external instruments, connections, mixer
Bluestone.Midi              Domain             MIDI 1.0 encoding, SMF, SysEx dialects, endpoint contracts, clocks
Bluestone.Profiles          Domain             device profiles and parameter maps: what an instrument understands
Bluestone.Signal            Domain             chain runner, built-in processors and their live forms, device catalog,
                                               signal graph
Bluestone.Infrastructure    Domain             project files, chain preset files, migrations
Bluestone.Playback          Domain, Midi, Signal   real-time MIDI engine, prepared plans
Bluestone.Plugins.Protocol  (none)             plugin control-plane frames and the shared-memory block exchange
Bluestone.Plugins           Plugins.Protocol   worker launch and supervision, crash recovery, hosting modes, scanning
Bluestone.PluginWorker      Plugins.Protocol   the worker executable that hosts plugins (a separate process)
Bluestone.Audio             Plugins, Plugins.Protocol   render graph, mixer strips and meters, audio file decoding,
                                               sample-rate conversion, disk streaming, plugin nodes, device output
Bluestone.Application       Audio, Domain, Engine.Protocol, Infrastructure, Midi, Playback, Plugins, Profiles, Signal
                                               sessions, editing commands, recording, routing resolution, hardware
                                               automation, live input, the plugin bridge, the project's audio graph,
                                               the engine supervisor
Bluestone.Presentation      Application        view models, no UI framework
Bluestone.Platform.CoreMidi Midi               CoreMIDI adapter (macOS)
Bluestone.Platform.Windows  Midi               WinMM adapter
Bluestone.Platform.Alsa     Midi               ALSA adapter (Linux)
Bluestone.Desktop           Presentation, Platform.Alsa, Platform.CoreMidi, Platform.Windows
                                               Avalonia views, platform selection; PluginWorker and Engine are built and copied
                                               beside it, never loaded into it
Bluestone.Engine.Protocol   (none)             the engine process's control channel: frames, messages, handshake (ADR 0044)
Bluestone.Engine            Audio, Engine.Protocol, Midi, Playback, Plugins, Plugins.Protocol, Signal, Platform.Alsa,
                            Platform.CoreMidi, Platform.Windows
                                               the engine process (ADR 0044), shipped with NativeAOT; started and
                                               supervised by Application's EngineSupervisor; runs MIDI playback, MIDI
                                               endpoints, live input and thru, the audio device, the audio graph,
                                               clips, meters, and the plugin data plane (by default on macOS;
                                               BLUESTONE_ENGINE=0/1 overrides)
Bluestone.Benchmarks        Application, Audio, Infrastructure, Platform.CoreMidi, Platform.Windows, Playback, Profiles
                                               performance measurements and probes (ADR 0012)
Bluestone.Tests.Unit        Application, Audio, Domain, Infrastructure, Midi, Playback, PluginWorker, Plugins,
                            Plugins.Protocol, Presentation, Profiles, Signal
Bluestone.Tests.Integration every project except Desktop and Benchmarks
Bluestone.Tests.Ui          Desktop; PluginWorker copied beside it, never loaded
```

The Rust crates in `src/native/crates/` are built by `dotnet build` through `src/dotnet/Native.targets`:

```text
bluestone_audio             built by Bluestone.Audio, which loads it in Bluestone's process (Devices/NativeMethods.cs)
bluestone_plugin_host       built by Bluestone.PluginWorker and loaded only there, never in Bluestone's process
bluestone_test_plugins      built by Bluestone.Tests.Integration and packaged as a VST3 bundle and a CLAP module
                            (NativeTestPlugins.targets); loaded by worker processes in tests
```

`DependencyDirectionTests` enforces the direction. It checks compiled assemblies, so it also allows
what a project uses through a transitive reference (Presentation may use Audio, Domain, Infrastructure,
Midi, Playback, Plugins, Profiles, and Signal, but not Plugins.Protocol or a platform adapter). It also
checks that the domain and `Bluestone.Plugins.Protocol` reference only the base class library, that
Presentation does not reference Avalonia, that `Bluestone.Plugins` does not reference the worker, and
that only `Bluestone.PluginWorker` builds or imports `bluestone_plugin_host`. `Bluestone.Midi` and
`Bluestone.Profiles` never reference each other.

### Tests

`Bluestone.Tests.Unit` is fast and deterministic. `Bluestone.Tests.Integration` uses real threads,
files, operating-system MIDI, plugin worker and scanner processes, and the Rust test plugins.
`Bluestone.Tests.Ui` runs Bluestone's own app and main window on Avalonia's headless platform: real
views, bindings, and UI thread, with no display.

The UI tests send mouse and keyboard input through the headless platform and check the project and view
models afterwards. They cover the inspector's sections (track, external MIDI and voice, connections
including a refused one and its message, racks, the add-lane menu with instrument parameters), clips
(dragging, resizing, renaming), the piano roll (drawing, selecting, moving notes), grouping, folding, and
muting a group, the keyboard shortcuts, Settings (audio, plugins and hosting), the DAW-first track path (new track,
instrument, audio path), a plugin MIDI effect whose
worker dies and restarts, and the mixer console (a fader dragged and undone, a send added, meters fed from
a meter source). Frames are saved to `bin/.../frames/` for looking at. `Avalonia.Headless.XUnit` targets
an older xUnit than the repository's, so the tests drive `HeadlessUnitTestSession` directly. The headless
platform has no macOS menu bar, so the window under test uses its own menu and key bindings, as on Windows
and Linux; separate tests check the macOS menu's items, gestures, and Window menu directly.

### Where does this belong?

| You are adding… | Put it in |
| --------------- | --------- |
| A musical concept or edit (a new event kind, a quantize rule) | `Bluestone.Domain`, with commands in `Bluestone.Application/Editing` |
| How a channel event becomes MIDI 1.0 messages (bank and program, value resolution) | `Bluestone.Midi/Wire/Midi1Encoder.cs` |
| How MIDI 1.0 messages from files or input become channel events | `Bluestone.Midi/Wire/Midi1Decoder.cs` |
| Reading or writing `.mid` files | `Bluestone.Midi/Files` |
| Recognizing a SysEx family (Universal, XG, GS, another manufacturer) | `Bluestone.Midi/SysEx` |
| Facts about one instrument (banks, voices, drum names, setup SysEx) | a JSON profile (shipped ones in `Bluestone.Desktop/Profiles`); the loader is `Bluestone.Profiles` |
| A hardware parameter automation can set (CC, RPN, NRPN, SysEx) | the profile's `parameterMap` ([profiles.md](profiles.md)); the loader is `Bluestone.Profiles/ProfileLoader.ParameterMap.cs`; translation is `Bluestone.Application/Routing/HardwareAutomation.cs` |
| An operating-system MIDI API | `Bluestone.Platform.<OS>`, implementing `IMidiEndpointProvider` |
| The project file format or a migration | `Bluestone.Infrastructure/Projects` |
| A built-in device | its definition in `Bluestone.Domain/Devices/BuiltInDevices.cs`, its processor in `Bluestone.Signal/BuiltIn`, its live processor in `Bluestone.Signal/Live`, both registered in `DeviceCatalog.BuiltIn` |
| A routing rule (what may connect to what) | `Bluestone.Domain/Routing/SignalRoutingValidator.cs` |
| How processed events reach the plan | `Bluestone.Signal/SignalGraph.cs`, then `Bluestone.Application/Routing/PlaybackRouting.cs` |
| An edit to chains, connections, instruments, the mixer, or roles | `Bluestone.Application/Editing` (`DeviceCommands`, `RoutingCommands`, `TrackRoleCommands`) |
| Group tracks: membership, mute and solo, folding | `Bluestone.Domain/Sequencing/GroupTracks.cs`; edits in `Bluestone.Application/Editing/GroupCommands.cs` |
| Track/Master audio-strip state and audio route purposes | `Bluestone.Domain/Mixing/Mixer.cs` and `Routing/SignalConnection.cs`; edits in `AudioStripCommands.cs` and `RoutingCommands.cs`; strip processing and meters in `Bluestone.Audio` |
| Audio processing on the real-time path (a node, metering, decoding, resampling, delay compensation) | `Bluestone.Audio` |
| How a project becomes audio (clips, chains, connections, mixer) | `Bluestone.Application/Audio/ProjectAudioGraph.cs`; the device and engine lifecycle in `AudioPlayback.cs` (in process) or `Bluestone.Engine/AudioHost.cs` with `Bluestone.Application/Engine/EngineAudio.cs` (engine process), both behind `IAudioPlayback` |
| Audio device access (a backend, a stream setting) | `src/native/crates/bluestone_audio` (Rust), its C ABI in `Bluestone.Audio/Devices/NativeMethods.cs` |
| How live input finds and plays its route | `Bluestone.Application/Live` (`LiveRoutePlan`, `LiveInput`) |
| How plugin devices are created, restarted, and moved between workers | `Bluestone.Application/Plugins/PluginDeviceHost.cs` |
| Hosting modes (how plugins share workers) | the user's settings in `Bluestone.Application/Plugins/PluginHostingSettings.cs`; worker keys in `Bluestone.Plugins` |
| Worker processes, supervision, scanning and quarantine | `Bluestone.Plugins` (`Workers`, `Scanning`); the plugin folders in `Bluestone.Application/Plugins/PluginLibrary.cs` |
| What a worker does with a plugin | `Bluestone.PluginWorker` (`IHostedPlugin`) |
| Loading VST 3 or CLAP binaries, plugin editor windows | `src/native/crates/bluestone_plugin_host` (Rust), its C ABI in `Bluestone.PluginWorker/Native` |
| How something is shown or edited | `Bluestone.Presentation` (logic), `Bluestone.Desktop` (views) |

### Abstractions

Interfaces exist where an implementation is substituted (per platform, or in tests) or where a layer
must call code it cannot reference:

- `IMidiEndpointProvider`, `IMidiOutput`, `IMidiInput`: each platform adapter, plus the loopback test double.
- `IMonotonicClock`: the system clock, and a virtual clock for deterministic tests.
- `IProjectCommand`, `IProjectMigration`: undoable edits and format upgrades.
- `ISignalProcessor`: each built-in device's processor (and test processors); `IReportingProcessor` is the optional
  report some of them give (notes the arpeggiator or transpose had to drop). `ILiveProcessor`: each built-in
  device's live form, a plugin MIDI effect on a live route, and a connection's forced channel.
- `IChainObserver`: what the signal graph needs from inside a chain (taps, instrument inputs).
- `IOutOfProcessRenderer`: runs plugin MIDI effects when the plan is compiled; the signal layer cannot reference
  the plugin bridge that implements it.
- `ILiveEventSource`: live input into a plugin instrument's node; the audio layer cannot reference the application
  that implements it.
- `IAudioRenderer`: what a device stream calls (the audio engine, a test renderer). `IAudioTimeline`: the transport
  the audio engine follows (the MIDI playback engine, a test timeline). `IAudioBackend` and `IAudioOutput`: where
  output streams come from (the operating system's devices through cpal, or a test backend whose devices come and
  go). `IStreamedSource` (internal): what the disk-streamer thread may call on a node that reads files.
- `IPluginScanner`: scanning in scanner processes, or a fake in view-model tests. `IHostedPlugin` (internal to
  the worker): a reference plugin or a VST 3 or CLAP plugin in the native host.
- `IUserInteraction`, `IUiDispatcher`: keep the UI framework out of the view models.

Everything else is concrete. SysEx dialects, for example, are static classes chosen by a `switch`
on the manufacturer ID, because nothing needs to swap them at run time.

## MIDI strategy

```text
                        BLUESTONE
                            │
                     Project domain
                            │
                     MIDI semantics
                            │
               ┌────────────┴────────────┐
               │                         │
            MIDI 1.0                  MIDI 2.0  (not built)
               │                         │
         byte encoding                  UMP
               │                         │
               └────────────┬────────────┘
                            │
                     MIDI transport
                            │
                         Devices


       SysEx interpretation is orthogonal:

                       Raw SysEx
                           │
               ┌───────────┼───────────┐
               │           │           │
           Universal      XG          GS
                        Yamaha       Roland
               │           │           │
               └───────────┴───────────┘
                           │
                  Semantic metadata
```

### MIDI 1.0: first-class

MIDI 1.0 is fully supported and is not a compatibility layer. Hardware instruments, Standard MIDI
Files, and plugin instruments all depend on it. Its specific concerns stay in `Bluestone.Midi`:

- The domain stores channel events, not messages: `NoteEvent`, `NoteOffEvent`, `ControllerEvent`,
  `ProgramEvent`, `PitchBendEvent`, `ChannelPressureEvent`, and `PolyPressureEvent`. Controller,
  pitch bend, and pressure values are `ControlValue`s at MIDI 2.0 resolution (32 bits). MIDI 1.0
  values are scaled up with the MIDI 2.0 min-center-max rule, so they scale back down exactly.
- `Wire/Midi1Encoder` turns events into messages. For example, a `ProgramEvent` (bank MSB, bank
  LSB, program) becomes CC 0, CC 32, then a program change, a `NoteEvent` (a note with a duration)
  becomes a note-on and a note-off, and values are reduced to 7 bits, or 14 for pitch bend.
- `Wire/Midi1Decoder` is the inverse, used by SMF import and recording. Bank selects on the same
  channel and tick as a program change are folded into it. Anywhere else they stay controller
  events, so what is sent is unchanged. `MidiOneOutputGoldenTests` checks that the MIDI test fixtures
  (`src/dotnet/TestFixtures/Midi`) play and export exactly the same MIDI 1.0 bytes.
- `Wire/ChannelMessage` is the compact MIDI 1.0 message (status byte plus data bytes). It is used
  in the playback plan and the real-time engine, which send only MIDI 1.0.
- `Wire/MidiWire` validates complete messages, and `Wire/MidiStreamParser` handles running status,
  realtime bytes inside other messages, and SysEx split across driver packets.
- `Files/` reads and writes SMF with running status, and pairs notes, including a note-on with
  velocity 0 counting as a release ([midi-files.md](midi-files.md)).

### MIDI 2.0 and UMP: designed for, not built

Bluestone does not send MIDI 2.0. The design leaves room for it:

- MIDI 2.0 extends MIDI 1.0. UMP (Universal MIDI Packet) is a packet format that carries both MIDI
  1.0 and MIDI 2.0 protocol messages. It is a wire representation, not Bluestone's model.
- A MIDI 2.0 encoder would sit beside `Midi1Encoder` (in `Bluestone.Midi/Ump/`), producing UMP from the
  same semantic operations. In MIDI 2.0 some operations become atomic: a `ProgramSelection` is one
  program change with a bank, not three messages.
- Transport would get a separate UMP send path with its own capability flag (ADR 0005). Platform
  adapters for Windows MIDI Services and Core MIDI's event lists are natural UMP endpoints.
- The playback plan compiler encodes every event with `Midi1Encoder`. It would pick the encoder for
  each output from its capabilities.
- The domain already holds controller, pitch bend, and pressure values at MIDI 2.0 resolution, and
  a program selection as one event. MIDI 2.0 also offers 16-bit velocity, per-note controllers, and
  per-note pitch bend, which Bluestone does not model. Some of this has no lossless MIDI 1.0 form.
  The MIDI 1.0 encoder already reduces values to 7 or 14 bits, and should report what was lost, in
  the same way SMF export does, once such data can be created.

### MIDI-CI: future

MIDI Capability Inquiry (Discovery, Profiles, Property Exchange) could let Bluestone ask a modern
device for its capabilities, program lists, and controller names, instead of relying only on
shipped profiles. It needs a paired input and output on one device, so it would sit above the
endpoint contracts, and what it learns would feed device knowledge, not transport. Most
hardware instruments do not answer MIDI-CI, so data profiles and the SysEx dialect interpreters stay essential.

### SysEx: always preserved, optionally understood

SysEx is handled at two levels:

1. **Lossless opaque transport.** A complete message is a `SysExMessage` (`F0`…`F7`, validated
   7-bit data, at most 1 MiB) in a `SysExEvent`. Bytes that are not one complete message (split
   packets, `F7` escapes, malformed SysEx) are kept as a `RawMidiEvent`. SMF import and export,
   project files, and playback carry both byte for byte. Unknown SysEx is not invalid SysEx.
2. **Semantic interpretation.** `SysExInterpreter.Interpret` recognizes Universal SysEx (`7E`,
   `7F`), Yamaha XG (`43`, model `4C`), and Roland GS (`41`, model `42`). It returns `null` for
   anything else. Interpretations are worked out when needed and never stored, so they can never
   replace or corrupt the original bytes. A message with a bad checksum is reported as such, not
   repaired. The MIDI monitor and the event list use them to name messages.

**Universal SysEx** (GM System On/Off, GM2 On, Identity Request/Reply, master volume, balance,
and tuning) is kept separate from manufacturer SysEx and does not depend on Yamaha or Roland.

**XG** (`XgDialect`) recognizes parameter changes, including XG System On and All Parameter Reset.
It sorts them into system, reverb, chorus, variation, insertion, multi part (with the part number),
and drum setup (with the note), and it recognizes bulk dumps with their checksum. Parameter names
within each block, model-specific extensions, and requests are future work. XG-specific support is deferred
(ADR 0041): the interpreter stays in the dispatch, but its tests are skipped and it is not extended.

**GS** (`GsDialect`) recognizes data set (DT1) messages: GS Reset, system mode, system, reverb,
chorus, common, part (using GS's own block-to-part numbering), and drum map. It checks the Roland
checksum (`SysExChecksum` in the domain), which profile parameter maps also use when they render
Roland or Yamaha parameter messages.

XG and GS each have their own model. They share only the `SysExInterpretation` base and the
dispatcher. To add a dialect, add a file to `Bluestone.Midi/SysEx`, add a case to the dispatch, and
add tests in `Bluestone.Tests.Unit/Midi/SysEx`.

Dialect interpreters understand a protocol family in code. Device profiles describe one instrument
as data. A profile's `protocols: ["xg"]` declares compatibility, but the interpreter reads XG
messages whichever profile a track is routed to.

### Device knowledge is not transport

| Concern | Examples | Lives in |
| ------- | -------- | -------- |
| Transport | Core MIDI, WinMM, ALSA, future Windows MIDI Services | `Bluestone.Platform.*` |
| Protocol | MIDI 1.0 bytes, SMF, future UMP | `Bluestone.Midi` |
| Dialect and device semantics | Universal, XG, GS, device profiles and their parameter maps | `Bluestone.Midi/SysEx`, `Bluestone.Profiles`, `Bluestone.Desktop/Profiles` |

An adapter never interprets what it carries, and an interpreter never cares where the bytes came
from (ADR 0005, 0007, 0023).

## Tracks, devices, and routing

```text
Arrangement
  Track (role: instrument, audio, hybrid, effect, group; optionally in a group)
    ├── clips (NoteClip, AudioClip)        musical content; never owns an endpoint or a device
    ├── automation lanes                    MIDI targets, device parameters by DeviceId, or instrument part parameters
    └── device chain (optional, one)        Arpeggiator → Transpose → Synth → Filter

Project
  ├── racks             free-standing chains that several tracks route into (one instrument instance)
  ├── instruments       external MIDI instruments: profile, operating mode, ports → endpoints
  ├── connections       the one routing model: events or audio, source → destination, channel mapping
  ├── track audio strips  gain, pan, audio mute/solo, fader automation
  └── Master              mandatory project strip, optional chain, fader/pan/device automation
```

### Tracks and clips

A track has one type and a role (ADR 0021). The role says what the track is for; it is stored and is
widened, never narrowed, to fit content, and changing it never discards anything. Clips decide what a
track holds (ADR 0020), and clips on a track never overlap. A `NoteClip` holds events relative to its
content origin and shows a window of them, so trimming loses nothing. An `AudioClip` holds a reference
to an audio file, a gain (-120 to 24 dB), and a fade-in and fade-out (lengths in ticks from its edges,
linear or equal-power); the audio engine streams it from disk (ADR 0032). `Track.ArrangedEvents` is
what the note clips play. `TrackRendering` adds MIDI automation lanes, sampled into channel events, and
returns device automation separately as parameter changes.

Loops keep their range apart from whether they loop (ADR 0039). The arranger loop (`ArrangerLoop`) is an optional
range and an enabled flag; only `ArrangerLoop.Active` reaches playback, the audio transport, and cycle recording.
A clip's optional `ClipLoop` (start and length in content ticks) makes the clip play from `ContentOffset` once, as a
pickup, and then repeat the loop region for as long as the clip lasts. Note clips produce their repeats in
`NoteClip.Arrange()`, when the plan is compiled and never on a real-time thread, with each pass's notes cut at its
end and controller state restored at each repeat; the number of arranged events is bounded and an edit beyond it is
refused. Audio clips are not time-stretched: an audio loop is a fixed stretch of the file that `ClipSource` maps
frame by frame, so any number of wraps can fall in one block.

### Groups

A track can be in a group track, and groups nest (ADR 0030). Putting a track in a group is one command
that also routes it: its own outgoing connections are parked in the project and replaced by a connection
into the group, and taking it out puts back those that still work. A group's mute and solo reach its
members (`GroupTracks.Playing`: the nearest explicit state wins; without groups the usual rule holds).
A folded group hides its members in the track list and the arrangement; folding is saved.

### Devices and chains

A `DeviceDefinition` is what a device is (data); a `DeviceInstance` is one configured occurrence with a
stable ID, parameters, bypass, and plugin state; a `DeviceChain` is an ordered list with one owner, a
track or a rack (ADR 0022). Processing is sequential, and passthrough is managed by the host: a device
is given only the event classes it handles, and everything else (SysEx, controllers it does not
declare) goes around it and is merged back in canonical order. Only an explicit filter removes events.
A chain carries a parallel bundle of notes, other events, and audio (ADR 0037): an instrument plays the
notes it handles and passes them on, so instruments in a row layer and a note effect after an instrument
still has notes to work on; an audio effect replaces the audio and passes events on; a note effect leaves
audio alone. `DeviceDefinition.EventThru` lets a definition end the note path or mix its input with its output.
A plugin with an event output (every plugin MIDI effect, and an instrument or audio effect that reports one) replaces
the chain's events with its own, of every class; nothing it was given passes on (ADR 0056). A MIDI effect runs when the
plan is compiled; an instrument or audio effect with an event output is a run-time source whose output reaches the
devices after it through routes fed from its audio-graph node. A bypassed device passes everything through, and a
plugin whose output replaces its input goes silent when it cannot run. Plugin instruments, like audio effects, have a
`sidechain` input.
The built-in note devices (Transpose, Event Filter, Arpeggiator, Note Source) run in
`Bluestone.Signal` when the plan is compiled, and in a real-time form on live input. The source devices bring signal
from anywhere in the project into a chain at their place, mixed with the chain's or replacing it: the Note
Source events, the Audio Source audio (built by the audio graph, at its gain). Instruments and
audio effects are plugins, which run in worker processes, never in Bluestone's process. Presets are
templates without identities: loading one creates new devices.

### Routing

Every route is a `SignalConnection` in the project's one list (ADRs 0023 and 0050). A connection starts at a
junction of a chain (ADR 0037): its input before the first device, the point after one device (a tap), or its
output (the track's or rack's). It ends at a track or rack, a chain input, an input port of a device inside a chain
(a receiver or sidechain), a part of an external instrument (port plus channel), or the Master. Audio routes state their purpose:
`Output` sends a strip to Master or its parent Group; `Send` copies audio to an Effect track, before or after
the source strip's fader and pan; `Internal` expresses advanced device-tap, receiver, or sidechain routes.
Event connections keep their existing meaning. A connection's `ChannelMapping` filters, forces, or remaps channels; clips are never changed to reach a
different part. Validation rejects connections that cannot work and every feedback loop. The track
inspector's External MIDI fields (Output, Profile, Channel, Transpose, Voice) are a view of this model
(`TrackOutputs`), and so is its **Audio to** (a track's primary audio output, ADR 0038), so the inspector,
the Device View's routed junctions and device inputs, and the routing inspector always agree. A new track, and a track that
gets an instrument while its sound goes nowhere, is given an explicit audio connection to the master
(`TrackSetup`, ADR 0038).

```text
Piano ───┐
Strings ─┼──► rack "Keys" [Synth → Delay] ──audio──► track "Keys" [strip] ──Output──► Master
Bass ────┘
Lead ──► [Arpeggiator → Transpose] ──► Hardware synth port B, ch 4
                 └── tap ──► track "Harmony"
Drums ──Output──► Group "Band" ──Output──► Master
Drums ──Send──► Effect "Room" ──Output──► Master
```

In the app, the Device View (ADR 0036) edits the selected track's chain, or a rack's chain after
"Edit" in the Racks section; Connections follows whichever chain the active Device View shows. Every edit is a
command, and one that would add a routing error is refused with a message. Consecutive edits with the
same merge key within a second (a slider drag) are one undo step.

### Mixer

Every arrangement track owns its mixer row and stable strip state; there is no separate mixer-channel
entity. Audio-capable Audio, Hybrid, Effect, and Group tracks have a fader, pan, audio mute/solo,
automation, and a post-strip meter. MIDI-only hardware tracks remain visible with their MIDI
destination/status but have no audio controls or audio meter. The always-present project Master is
not an arrangement track: it owns its fader, pan, mute/solo, meter, automation, and optional device
chain, and stays at the console's right edge.

An ungrouped track's `Output` goes to Master; a grouped member's goes to its parent Group. A Group
sums its direct members into its chain, then applies its strip and routes to its parent or Master.
`Send` routes target Effect tracks only; sends sum at the Effect chain input, the chain runs once,
then the Effect strip applies before its ordinary output. Sends tap before or after the source fader
and pan. `Internal` routes are reserved for explicit junction/device-input connections and do not
become strip outputs or sends. The Master sums ungrouped track and top-level Group outputs, processes
Master devices in chain order, then applies Master fader and pan before final output. Routing validation
checks output, send, and internal audio edges together for cycles.

The mixer console can be docked in the main window, hidden (the top bar's **Mixer** toggle brings it back), or
detached to a window. Selecting a track strip follows track selection in the arranger and Inspector. Master is
independently selectable; selecting it leaves no arrangement track selected and puts Master gain, pan,
mute, solo, and chain in the Inspector. Selecting a track restores that track's Inspector scope. The
strip controls edit the same saved state and route graph as the Inspector.

Mixer-strip and Master meters default to **Peak + RMS**: post-fader peak hold falls at 20 dB/s and
RMS uses a 300 ms time constant. The console also offers **VU** (average-rectified level with 300 ms
ballistics; app-local reference from −36 to 0 dBFS, default −18 dBFS), **K-20**, **K-14**, **K-12**
digital scales with their 0 references at −20, −14, and −12 dBFS, and ungated **LUFS-S** (standard
stereo channel weighting over the trailing three seconds of K-weighted energy). K-System references
are digital scales, not room calibration; VU reference is not acoustic SPL calibration. LUFS-S shows
a warming-up/not-ready state until three seconds of valid samples have accumulated and after a
discontinuity. Each strip draws one stereo `LedLadderMeter`, beside a `ConsoleFader` and `ConsoleScale` on the
same console taper (`ConsoleRail`, −60 to +6 dB) and a display-only `GainLedGutter`; the mode changes its scale and
ballistics, not the meter count. In Peak + RMS, each column fills brightly to RMS and extends more dimly to the
falling peak, with a separate held-peak marker. If RMS is above the falling peak, a thin marker line in the theme's peak marker color
(white by default; it can be turned off in Settings ▸ Display) marks the peak within the bright fill. Meter mode and VU reference are saved in
application-local settings, not the project; they do not change Device View junction meters. The
former Bar/Round presentation setting was removed; older settings files still load. A focused BenchmarkDotNet
ShortRun covered warmed 128-frame Peak+RMS/VU/LUFS-S processing and build/preparation/reused-snapshot
cases; it reported no managed render allocation. Three iterations had wide intervals and synthetic
fan-out, so it does not measure device/plugin callbacks or establish an xrun, deadline, or performance
bound (ADR 0050).

The inspector's Audio Clip section edits the selected audio clip's gain and fades; the arrangement
draws the fades.

### From project to plan

`PlaybackRouting.Prepare` resolves each external instrument's profile and ports against what is
available, then `SignalGraph.Evaluate` renders every track (mute and solo apply to a track's own
content, and a group's to its members' content), runs every chain in dependency order, follows every
event connection, and collects: external-instrument part feeds, software-instrument feeds (merged from
every source, which drive plugin instruments in the audio engine), parameter feeds for devices that do
not run in Bluestone's process, and diagnostics. Each part with an available endpoint becomes a
`PlanPart`; parts sharing an endpoint share an output slot. The compiler encodes MIDI 1.0 at the edge
and orders the plan by tick, phase, origin track, and index, so projects migrated from format 3 send the
same bytes (`Format3EquivalenceTests`). The real-time engine plays the plan (ADR 0006).

### From project to audio

`ProjectAudioGraph` turns the project into a render graph (ADRs 0032 and 0050): audio clips, plugin
instruments and effects in chain order, explicit Output/Send/Internal routes, track-owned strips,
Groups, and the mandatory Master chain and strip. Node and strip state live across rebuilds, so an edit
while playing does not restart a clip's stream, lose a plugin's notes, or reset a meter. `AudioEngine`
renders the graph in fixed 256-frame blocks; in the default buffered mode a .NET thread renders ahead into
a ring that the Rust device callback only copies from. The MIDI playback engine is the one transport the
audio engine follows (`IAudioTimeline`), so audio and external MIDI stay in time. `AudioPlayback` opens
the device, falls back to the default output when the chosen one disappears, and waits for a device when
none can open. Audio input is not implemented yet; [ADR 0058](adr/0058-audio-input-clocking-and-drift.md)
decides its design for Slice 2: a separate stream on the same clock as the output, the output device owns the
block, input reaches it at a fixed delay per epoch, and capture pauses while the output is on a fallback device.

With the engine process (the default on macOS, `BLUESTONE_ENGINE=1` elsewhere, ADR 0044) the device, the render, clip streaming, and the
plugin data plane run in `Bluestone.Engine` (`AudioHost`), rendering in the device callback by default.
Bluestone describes the graph (`ProjectAudioGraph.Describe`) for the stream the engine opened and hands it
over as an `AudioGraphImage` file, with each plugin instance's block exchange; the engine realizes it off
the real-time thread and attaches to the exchanges of workers that Bluestone still supervises
(`AttachedPluginInstance`). `EngineAudio` mirrors the device's state, meters, and figures. The Audio
window and the mixer read either through `IAudioPlayback`. The engine control channel is protocol 18,
paired with graph image version 8, whose event wires and event-only nodes carry a plugin's output events to the plugin
instruments after it ([ADR 0057](adr/0057-single-engine-graph.md) phase P2b-1).
The version handshake rejects a mismatched Engine binary.

**Implemented first-session behavior:** the default metronome click is rendered as audio on the Master
in both local and engine-hosted modes, without a MIDI endpoint
([ADR 0017](adr/0017-recording-and-note-editing.md)). It enters after the Master device chain and
before the Master strip's gain, pan, mute, and meter. Playback supplies coherent beat, meter,
tempo-map, count-in, and transport timing; audio schedules clicks against heard time rather than the
graph-ahead position. Count-in, tempo and meter changes, seeks, and loop wraps are handled. Playback
publishes a coherent click/timing snapshot; the audio reader makes one version-checked attempt and
uses its last complete snapshot if publication overlaps, without spinning. Click candidate checks
are bounded from the 200 ms late-click lookback, the block duration, and the 40 ms click duration;
the budget is derived per block rather than capped at a fixed count. A warmed callback test confirms
zero managed allocations. MIDI-click options are deferred.

The application sends effective click state in playback-command order; the engine replays it after a
restart while leaving transport stopped. The audio-click command was introduced in protocol 13
([ADR 0044](adr/0044-engine-process.md)), with no project-format or plugin-protocol change.

On a clean install the system-default output starts and audio is enabled. Explicitly saved audio
on/off, device, and host choices remain authoritative. On Windows ASIO remains selectable but is not
preemptively selected ([ADR 0046](adr/0046-windows-asio-audio-host.md)). Recording preferences are
intended to be app-wide; their persistence is not yet implemented.

### Delay compensation

With low-latency monitoring off, paths through the render graph are delay-compensated (ADR 0035). A node's output lags by its own
latency (for a plugin, its pipelining plus the plugin's reported latency; 0 for clips) plus its slowest
input's. At every summing point (a node's input, a track/Group/Effect strip, the Master, through outputs and sends)
faster arrivals are delayed to match, by delay lines kept across graph rebuilds. The engine renders the
master's latency ahead of the transport, so audio, plugin instruments, and external MIDI line up. A plugin
that reports a new latency gets the graph rebuilt. With low-latency monitoring (Audio Settings), the
instrument played live skips its compensation delay. Mixed live and playback paths have known alignment limitations,
including with a Master chain and unequal branches; see [#147](https://github.com/djflan/Bluestone/issues/147).

### Live input

Live notes (audition, MIDI thru, the on-screen and computer keyboards) follow the track's live routes: every
instrument they reach through the whole chain and its connections, through every device on the way (ADR 0035,
ADR 0037).
Built-in devices run in a real-time form that puts out the same notes as at plan time
(`Bluestone.Signal/Live`); a plugin MIDI effect runs in its own instance; a plugin instrument is played
through the audio engine, an external one by MIDI out. `LiveInput` (`Bluestone.Application/Live`) runs
one route per track: on the audio thread for a plugin instrument, otherwise where the input arrives, and
on a live thread for what comes later (arpeggio steps). A route that changes first releases the notes it
sounds, so nothing hangs. While live input plays a plugin instrument, the engine switches to a shorter
render-ahead queue. With the engine process, every live route runs in the engine (ADR 0044 step 7): live notes
into a plugin instrument are rendered in its device callback, and the monitored instrument and plugin MIDI effects run
at pipeline depth 1. Routes can also start after a plugin that produces events (ADR 0056), with the plugin's
`PluginNode` as their source, in playback and live alike. Recording captures the input before any device. Instrument setup continues to
go to the route's external endpoint; the audio metronome is rendered on the Master as described above.

### Automation

Automation is separate from signal flow (ADR 0024). A MIDI lane targets a controller, pitch bend, or
pressure on a channel, and becomes events. A device lane targets a parameter of a device by ID: it does
not pass through the devices before it, it is never encoded as MIDI, and reordering or moving devices
does not retarget it. Built-in processors apply it at its tick; other devices receive it as a parameter
feed for their worker.

A hardware lane targets a parameter of an external instrument's part (ADR 0031): the instrument, its
port, the channel, and the parameter's key in the instrument's profile. The profile's parameter map says
how the parameter is set: a 7- or 14-bit controller, an RPN or NRPN (followed by the RPN null unless the
profile says otherwise), or a SysEx template with the value (whole or in bit slices such as nibbles), the
channel, a device number byte, and a Roland or Yamaha checksum ([profiles.md](profiles.md#parameter-map)).
When playback is prepared, `HardwareAutomation` samples the lane, scales its normalized values to the
parameter's range, and sends a value only when it changes and at most once per 20 ms of song time per
parameter (a change that comes sooner waits, so a ramp still ends on its last value). The MIDI goes to
the part's endpoint as a `ParameterPart`, ordered like everything else by tick, phase, the lane's track,
and index, after that track's own events at the same tick and phase. It is sent whether the lane's track
is muted or not; when two lanes control the same parameter of one part, the first in track order is sent
and the other is reported. On play, seek, and loop wrap the latest RPN, NRPN, or SysEx change of each
parameter is resent whole; controller mappings are chased as controllers. MIDI file export writes the
same MIDI on the lane's track. A lane whose instrument, port, profile, parameter, or endpoint is missing
is kept and reported. There is no "external instrument device": the target names the part, as
connections do.

### Workspace and Device Views

The window is a semantic workspace (ADR 0036): a top bar whose approved transport placement is one consolidated
unit; the arranger over a detail region of tabs (Device Views, mixer, piano roll, event list, MIDI monitor, messages);
a left and a right side region (inspector, Browser) of one fixed, equal width (`Width.SidePane`) running down to
the status line; and the status line, whose ends hold the inspector and Browser toggles. There are no border rails
(ADR 0036, 2026-11-29 note). `WorkspaceViewModel` owns the views and their placement (docked, collapsed,
detached); the desktop layer reflects it and opens a `ViewWindow` per detached view.

The transport contract ([issue #148](https://github.com/djflan/Bluestone/issues/148), ADR 0036's 2026-11-30
supersession note) replaces the earlier footer/overflow placement. The selected direction is round 5 concept 03
**"All lamps"**, using adaptive stress-test card 03's widths in the
[saved handoff](https://github.com/djflan/Bluestone/issues/168). The unit must stay in one horizontal row with controls present:
no wrapping, disappearing controls, or **More** flyout. Play/Stop shares one target; permanent locate lamps
provide start/back-one-bar/forward-one-bar; Record and the Loop, metronome, Pre/count-in, and computer-keyboard
mode lamps stay inside the unit. MIDI input is status-only. Record glows red during count-in/recording, and
count-in position and beat indication are red. During count-in, elapsed-time text is replaced by the count-in label
at normal width; compact width omits the label, and the tooltip retains elapsed time. Tempo and meter are stacked
inside one edit target, opening labeled fields in a flyout. Transport flyouts follow their window-relative anchors
across resizing and route editing keys through the same commit/cancel handling. Preserve the loop-range readout,
loop editing, full keyboard settings/readout, editing commits, shortcuts, focus/return behavior, and accessible
names and states. Loop, count-in, and computer-keyboard settings open from a popover on each lamp (right-click,
Shift+F10, or the menu key), not from secondary buttons; the keyboard lamp shows no octave. Panic sits at the
unit's right end. The project's name is the window title's and is not repeated in the top bar.
Elapsed time may move to a tooltip at compact width (a window narrower than 1280 DIP), not controls. Surrounding
top-bar and workspace behavior must remain intact. Below the 1040-DIP minimum window width, the Inspector and then
Browser collapse so the arranger stays usable; both can be reopened from the status bar or View menu.

Beat lamps are `LedBar`s bound to `MainViewModel.TransportBeatSegments`. `MainViewModel` derives the fade from the
application-wide `DisplayViewModel.BeatLamps` setting (Trail or Flash, saved in the display settings, not the
project): `TransportBeatFade` is three beats at the tempo and meter under the playhead for Trail, or 0.45 s for
Flash, and `TransportBeatsFlash` makes each bar momentary while the transport rolls. The timing is display motion
on the LED clock (`LedMotion`), not engine timing.

This is a Presentation/Desktop change: Presentation derives observable meter/beat and control state from
existing playback state; Desktop owns composition, lamp visuals, adaptive sizing, and text fitting, using current
theme and `Font.*` tokens and semantic buttons/toggles. Reuse existing transport, seek, and edit commands.
Counter widths follow meter/layout bands through 16 beats, never the current beat, text length, playback state,
or enabled modes; segments stretch or shorten within the box and extreme position, time, and tempo text shrinks
rather than clipping or moving controls. The loop-range readout is sized to its text and changes width only when the
loop is edited. No domain musical-time, engine scheduling/timing, project-format, or engine/plugin protocol
change is part of this redesign. Presentation support beyond 16 beats and text beyond four-digit bars is
deferred, not a musical-model clamp; project values must not be restricted or corrupted to fit the UI.
four-digit bars remain in the intended validation scope. Windows running-app validation at 1040/1440 DIP is
complete, and the user approved the running app. The selected mockup is not a hardware/timing claim.

ADR 0051 specifies Settings as a bounded, right-anchored, non-dockable popover over the visible workspace, not a
`WorkspaceViewKind`. `SettingsViewModel` remains independent of its desktop host; the existing Audio, Plugins, and
Display pages, their entry points, and their apply/save behavior are retained. The pages and picker must remain
usable at compact and normal window sizes. Done, Escape, or focus or a click outside it closes the popover;
opening or closing Settings alone does not change project or workspace state, except that a field edit
still being typed is committed when focus moves into Settings, as on any focus change. Closing it with a nested
color-picker preview pending cancels the preview. Project and workspace commands close it before they act.
Headless UI tests cover the popover and its dismissal and focus behavior at 1040 × 640 and 1440 × 900; the
running app, HiDPI, and screen readers are not yet verified.

View state and model state are kept apart. A `DeviceViewViewModel` holds only what it shows (following the
selection, or locked to a track or rack by ID) and its presentation (collapsed devices, selection, scroll); the
chain and its devices are the project's and change only through project commands, so several Device Views over
one chain share devices but not presentation. The Browser (`BrowserViewModel`) is a palette: dropping onto a
Device View picks the chain and gap, or, over the middle of a device's panel, the device to replace
(`DeviceCommands.ReplaceDevice`: one undo step, a new device identity, a plugin started in its worker before the
project changes); Return inserts into the most recently active Device View that shows a chain, or nowhere.

Between panels, each junction is a `ChainJunction` drawn from a `JunctionSignal` (ADR 0037): one round MIDI LED
at the seam's foot, lit while notes are held, under a narrow stereo `LedLadderMeter` with its clip lamp (the "Pip Foot"
layout, 18 DIP wide; ADR 0037). The LED is always drawn; the insertion + floats over the ladder's lower end while the
seam is hovered or keyboard-focused. The ladder follows Settings ▸ Display's **Levels
show** (`LadderLevels`): the peak alone (the default) or the average with the held peak above it. They update each
frame and redraw only when what they show changes. The update does not allocate, except that while a junction is
hovered its tooltip text is rebuilt when its signal changes. Under the approved Out boundary contract (ADR 0055), the
full seam immediately before Out represents the final chain junction, before the owning Mixer strip's fader; Out
represents that strip's post-fader output using its existing state. The Master chain uses the Master strip. Out is a
terminal boundary concept, not an arbitrary movable chain node. Where
there is no corresponding audio Mixer strip, including rack or MIDI-only chains, the existing `ChainOutMeter` remains
the fallback and shows the chain's last junction with a dB scale and peak readout. A junction is metered only while
a visible Device View watches it (`IAudioPlayback.WatchJunctions`). A junction also aims the Browser at its gap
(`DeviceViewViewModel.InsertionGap`), opens the routing inspector from that point, and marks a junction that is routed
on. Receivers and plugin sidechains show their source and change it through one `SourcePickerViewModel`, which offers
only points the routing validator accepts. `Theme/MeterGradient` has independent Mixer, Chain, and Gain instances,
each with its own version, change event, and brush caches. Mixer ladders use `MixerGradient`; Device View junction
and Out ladders use `ChainGradient`; fader gain LEDs use `GainGradient`. Each gradient has 2 to 8 color stops.
The junction's MIDI LED uses one `MidiColour`; clip lamps stay fixed red outside the gradients. These and the level
style are application preferences (`DisplayViewModel`, `display-settings.json`), not project data. Clip lamps follow
actual over-level events, not the decaying display peak; their shared hold setting is a mixer preference. As of
ADR 0053, the old gradient, MIDI-color, and peak-marker keys in `display-settings.json` are ignored rather than
migrated; the theme supplies their defaults. The former junction size, LED shape, and position settings were removed.

`Controls/LedMotion` is a shared UI-thread frame clock with one loop per window, driven by
`TopLevel.RequestAnimationFrame` only while LEDs are changing. Controls retain brightness state and use cached
brush/glow steps; no animation work is added to the audio or MIDI real-time paths. The LED fade and warm-up
settings (`DisplayViewModel.LedFade`, `LedWarmup`) default on and are independently switchable; the `Controls/LedFade`
panel applies the fade to transport keys. Both settings are effectively off under macOS Reduce motion
(`NSWorkspace`) or the Windows client-area animation preference, refreshed at startup and main-window activation;
if that preference can't be read, `SystemMotion` reduces motion and traces one warning. Linux currently uses only
the application switches because its system preference is not detected; cross-desktop support is tracked in
[issue #156](https://github.com/djflan/Bluestone/issues/156).
Headless manual-clock tests cover transitions and settling; ADR 0043 records the measured allocation scope
and the unverified compositor and platform-preference paths.

Time navigation is one pure model, `TimelineViewport` (zoom in pixels per quarter and scroll, anchored zoom, fit),
with one ruler gesture, `RulerNavigationGesture`, in the arrangement and the piano roll, each keeping its own state:
a click seeks, a vertical drag zooms around the position first pressed, and a horizontal drag scrolls. The
arranger's loop strip is reserved for loop editing (`LoopStripDrag`, committed once on release).

Layout is local state, never project state: `WorkspaceStore` keeps user defaults and per-project state as small
versioned JSON in the settings folder, with window bounds per display configuration. `LayoutRecovery` never
restores a window off-screen; a detached Device View whose monitor is missing is docked as a detail tab
(`IsAwaitingDisplay`) while keeping its saved window, and is detached again when that monitor returns. A Device
View saved as collapsed by an older layout is also docked as a tab on restore. Colors, type, spacing, and device-panel geometry are design tokens in `Theme/Tokens.axaml`, following
the **Signal & Surface** design language ([guide](design-language.md), ADR 0052, amended 2026-12-04).
Bluestone is the professional studio/environment, not itself one instrument; hardware, plugins, and Bluestone
devices remain peers within it. Language rules stay separate from theme values. Colors, the meter gradients,
and the MIDI and peak marker colors form a theme (ADR 0053): **Slate Studio**, the default (`dark`), ships with
the token values. The user's copy is `themes/slate-studio.json` in the settings folder, applied at startup by
`Theme/ThemeApplier`. The owner accepts the single-user break: the former `themes/dark-sodalite.json` is not
read or migrated, so custom values stored only there must be set again in Settings ▸ Display; a missing new
file uses the shipped defaults. The naming change does not change palette values or runtime visual behavior.

`Bluestone.Presentation` owns theme data and persistence (`ThemeDefinition`, `ThemeStore`). The generated
`themes/slate-studio.json` also persists stable shipped string metadata on creation and every save, including
after Reset theme: `name` is `Slate Studio`, `description` is
`Dark slate surfaces and vivid signal accents for a professional studio workspace.`, and `author` is
`Dan Flanigan` (the theme's author, not the user editing colors). These are not editable Settings preferences
or sparse color overrides; missing metadata uses the shipped metadata. The separate JSON `about` member is
the Settings hand-editing/fallback warning, not a theme description. ADR 0053's metadata amendment retains
theme format `version: 1`: this additive descriptive metadata does not change color interpretation, sparse
overrides, reset behavior, or rendering. The version identifies the JSON format, not a theme-content revision;
this is not a promise that older writers preserve the new fields. The no-migration decision for the old theme
file remains unchanged.

Shared custom controls (`SquareKey`, `TextKey`, `PowerGlyph`,
`Knob` arc rings, `RecessedWell`, `GutterPanel`, `DeviceCardPanel`) draw its keys, wells, and gutters; custom-drawn glows
use `Theme/Glow`'s exponential falloff.

### Plugin workers

Third-party plugins are hosted in separate worker processes (ADR 0025), never loaded into Bluestone's own
process. Process isolation is crash isolation, not a security sandbox. VST 3 and CLAP plugins are loaded by the
Rust plugin host inside the worker (ADR 0033). The user chooses how plugins share workers (ADR 0034): together,
by manufacturer, by plugin (the default: one worker per plugin module), or individually, with a mode per plugin
that overrides the global one. These are user settings (`PluginHostingSettings`), not project data;
`PluginDeviceHost` applies them and moves running plugins with their state, and a worker crash marks every
device in it Crashed and says which went down together. When the plan is compiled, a plugin MIDI effect runs in
its worker over the arrangement and its output replaces the chain's events (ADR 0028, ADR 0056). A plugin's
editor opens in a separate window owned by its worker; `PluginEditorWindows` hides and shows editors as the
selection moves and keeps per-editor pins. The global computer-keyboard MIDI state controls key forwarding in
supported macOS and Windows editor windows, while Caps Lock observations and the transport and editor controls
update the same state (ADR 0040). Linux X11 plugin-view input is not forwarded. Modules are scanned in their own scanner processes from a list of
plugin folders; the Plugins view (Window ▸ Plugins… on macOS, File ▸ Plugins… elsewhere) rescans them and
retries quarantined modules, and plugins it finds join the device catalog without a restart. See
[plugin-hosting.md](plugin-hosting.md).

## Known compromises

Deliberate for now, each with a known cost:

- **Notes are MIDI 1.0-shaped.** Note velocity is 7-bit (MIDI 2.0 has 16 bits), and notes have no
  per-note attributes, controllers, or pitch bend. See [Future compatibility notes](#future-compatibility-notes).
- **RPN and NRPN in clips stay controller sequences** (CC 101/100 or 99/98, then 6 and 38). Folding them
  into single parameter events cannot always reproduce the original bytes. For example, a message that
  sends only CC 6 leaves the device's previous LSB in place. A MIDI 2.0 encoder could translate the
  sequences as it sends them, as the MIDI 2.0 translation rules describe. (Automation of a mapped RPN or
  NRPN parameter always sends the whole sequence.)
- **Sixteen channels.** `MidiChannel` is 1 to 16. UMP adds 16 groups. The group belongs to an external
  instrument's port and its endpoint, not to the music or to connections.
- **The playback plan is MIDI 1.0.** `PlaybackPlan` and `ChaseState` hold encoded `ChannelMessage`s,
  so chasing controller state on seek is worked out in MIDI 1.0 terms. A MIDI 2.0 output would need
  its plan entries in UMP form.
- **`EventPhase.BankSelect`** (ADR 0003) applies only to bank selects that are not part of a
  `ProgramEvent`. A `ProgramEvent` sends its bank select messages in the program change phase,
  directly before its program change.
- **Render-ahead latency depends on where audio renders.** In the engine process (ADR 0044; the default on
  macOS, `BLUESTONE_ENGINE=1` elsewhere) the render-ahead and live queues default to 0: audio renders in the
  device callback and the queue adds no latency, because the engine's small heap keeps collections out of the
  callback (ADR 0043). In Bluestone's own process (the default on Windows and Linux, `BLUESTONE_ENGINE=0` on
  macOS) the render-ahead queue defaults to 1024 frames (21.3 ms at 48 kHz) and adds that much output latency,
  because .NET garbage collection pauses there were measured to need it (ADR 0032); while live input plays a
  plugin instrument the live queue (512 frames, 10.7 ms) is used. All four are settings.
- **Opening a device restarts plugins.** Plugins cannot change rate while running, so each time a device
  opens every plugin instance is created again at its rate from its live state; an open editor closes.
- **Plugin MIDI effects are rendered into the plan, and played live separately.** When the plan is
  compiled, each plugin MIDI effect runs a fresh copy in its worker over the arrangement (ADR 0028); live
  input goes through the device's running instance (ADR 0035). Each render is independent, so the plan
  cannot reflect what the live instance does.
- **Events after a plugin instrument or audio effect with an event output exist only while it plays** (ADR 0056).
  They are not in the plan, so playback note lights after it stay dark (live lights work), and an offline render would
  have to drive its routes from the audio graph.
- **Live input ignores device automation** of built-in devices: they run live at their stored values.
- **Live input does not bring in a receiver's source**: a Note Source passes or stops the track's own live notes
  only (ADR 0037).
- **Audio input will need one clock domain** (ADR 0058, Slice 2): input and output on one interface, or a
  combined device on macOS. Two independent interfaces work only as a macOS combined device, and Bluestone does
  not resample between clocks. On WASAPI, audio input needs the Automatic rate.

### Not verified on hardware

Built and tested automatically where a test can reach, but not yet checked by a person on real devices (see
[hardware-test-plan.md](hardware-test-plan.md)): listening to Windows WASAPI or Linux ALSA output; unplugging a
physical audio device (tested with a test backend); Linux plugin editors and hand-checking Windows editor resize,
focus, and multi-monitor behavior; physical Windows MIDI/hardware live-input latency (software loopback is measured,
but misses the 2 ms live target); third-party plugins through the audio engine on a real device; a profile parameter
map on a hardware instrument.

## Future compatibility notes

These notes preserve analysis for possible future protocol work. They are not scheduled roadmap commitments;
the current priorities are in [roadmap.md](roadmap.md) and the [Release 1.0 plan](https://github.com/djflan/Bluestone/issues/169).

### 16-bit velocity

Note and release velocity move to MIDI 2.0's 16 bits, the same way controller values did:

- `Velocity` holds 16 bits, scaled from MIDI 1.0 with the min-center-max rule, so every 7-bit
  velocity converts up and back down exactly. Imported songs keep playing byte for byte, and
  `MidiOneOutputGoldenTests` checks it.
- `Velocity.Value` is removed rather than given a new meaning. In its place come `ToSevenBit()`
  and a 16-bit accessor, so every use has to be revisited. The MIDI 1.0 side (`ChannelMessage`,
  the playback plan, the metronome) takes a plain 7-bit value, and `Midi1Encoder` converts.
- A note-on is always sent to MIDI 1.0 with velocity 1 or more, because 0 there means note-off. A
  small 16-bit velocity that scales down to 0 is sent as 1.
- Bluestone notes keep requiring a velocity above zero. MIDI 2.0 allows a silent note-on at
  velocity 0, but nothing can create one yet.
- Editing shows and steps velocity in familiar 1–127 units (velocity lane, Alt + ↑ / ↓, event
  list, inspector, computer keyboard) and stores the exact scaled value. Nudging a
  higher-resolution velocity snaps it to the 7-bit grid.
- Velocity edits (scale, compress, humanize, ramps) keep calculating in 7 bits at first, so
  results match today exactly. Calculating in 16 bits is a separate, deliberate change, because
  results would then round differently.
- Release velocity gets the same treatment, for `NoteEvent` and `NoteOffEvent`.
- The project file stores 16-bit velocities, which needs a new format version and a migration that
  scales the stored 7-bit values ([project-format.md](project-format.md)).

Not included: MIDI 2.0 note attributes (articulation, per-note pitch) and per-note controllers.
They follow once a MIDI 2.0 endpoint can play them.

### Controller ranges and steps

MIDI 2.0 messages always carry a controller's full range. Which part is meaningful is device
knowledge. MIDI-CI Property Exchange describes it per controller (the Controller Resources
specification) in one of two ways. `stepCount` quantizes the full range into N steps, and is the
preferred method. `minMax` marks a sub-range, and is intended for legacy products. An entry uses
only one of them.

Bluestone keeps events at full resolution and treats ranges and steps as profile data.
`ProfileController` (number, name, default) could gain optional `steps` or `min`/`max`, written by
hand for legacy instruments or filled in from MIDI-CI later. Controller lanes would then snap drawing
to the steps and show values in the device's own units. (Parameter map entries already have their own
`min` and `max`.) Nothing supplies this data yet, so it waits.

## Outside the current implementation

Not built. The product roadmap decides priority; this list records architectural seams and present limits:

- **Audio**: audio input and recording, compressed formats (FLAC, MP3, Ogg; only WAVE and AIFF play),
  send and fader automation, and fade curves other than linear and equal power.
- **Plugins**: editors embedded in Bluestone's window (they are separate windows), workers for a second
  architecture (Intel-only plugins on Apple silicon are refused), SysEx to native plugins, note
  expressions, and routing the MIDI that plugin instruments put out.
- **MIDI 2.0** transport and UMP, **MPE**, and per-note controllers.
- **Visual node-graph editing** and **feedback routing** (loops are refused).
- **Workspace**: vertical device chains, auto-collapse of device panels, nested and container devices in the
  Device View, modulators, windows holding several views, and free docking.
- **Groups**: drag and drop into a group, and a folded group's lane summarizing its members' clips.
- **Operating-system sandboxing** of plugin workers is not planned: crash isolation with hosting modes
  instead (ADR 0034).

## Decisions at a glance

| Decision | Recorded in |
| -------- | ----------- |
| The domain is protocol-independent; MIDI sits at the edges | ADR 0018 |
| MIDI 1.0 remains first-class | ADR 0018 |
| MIDI 2.0/UMP is a future protocol target; UMP is not the domain model | ADR 0018, ADR 0005 |
| Simplicity over speculative abstraction | ADR 0018 |
| Raw SysEx is preserved losslessly | ADR 0019 |
| SysEx interpretation is optional, derived, and extensible; XG and GS are dialect interpreters | ADR 0019 |
| Device semantics are independent of platform transport | ADR 0005, ADR 0007, ADR 0023 |
| Tracks hold clips; note clips, audio clips, and automation lanes | ADR 0020 |
| Track roles are stored and reconciled; conversions never discard | ADR 0021 |
| Device chains with stable identities; passthrough by event class | ADR 0022 |
| One routing model of connections; external instruments are entities; pre-format-6 mixer channels | ADR 0023 (superseded for mixer ownership by ADR 0050) |
| Device automation targets parameters, separate from signal flow | ADR 0024 |
| Plugins run out of process; isolation is not a sandbox | ADR 0025 |
| C# first; Rust only for measured or native-interface needs | ADR 0026 |
| Project format 4 and its migration | ADR 0027 |
| Plugin MIDI effects run in their worker when the plan is compiled | ADR 0028 |
| A plugin with an event output replaces the chain's events; plugin instruments have a sidechain | ADR 0056 |
| A group's mute and solo reach its members; joining a group routes into it; folding is saved | ADR 0030 |
| Hardware parameters are automated through profile parameter maps, translated when the plan is compiled | ADR 0031 |
| Audio: cpal output in Rust, the graph in C# rendered ahead into a ring, one transport | ADR 0032 |
| VST 3 and CLAP through a Rust plugin host loaded only in the worker | ADR 0033 |
| Users choose how plugins share worker processes; by plugin by default | ADR 0034 |
| Live input through every device on the live route; a live render-ahead queue; plugin delay compensation | ADR 0035 |
| A semantic workspace; Device Views own presentation, the project owns devices; layout is local state | ADR 0036 |
| A chain carries notes, events, and audio in parallel; instruments pass notes on and layer | ADR 0037 |
| New tracks are hybrid and heard through explicit connections | ADR 0038 |
| Loop ranges are kept apart from looping; clip loops repeat at plan time within a bound; introduced in project format 5 | ADR 0039 |
| Floating plugin editors follow the selection, can be pinned, and can send their keys to Bluestone | ADR 0040 |
| Bluestone is a device-centric production DAW; routing depth is progressively disclosed | ADR 0041 |
| Bluestone alone, with plugins, with hardware, or any mix is a complete studio with the same timing guarantees | ADR 0042 |
| Track-owned strips, routable Effect tracks, Master processing, and format 6 | ADR 0050 |
| Settings overlays the visible workspace in a right-anchored, non-dockable popover | ADR 0051 |
| Audio input: separate streams on one clock; the output device owns the block; no resampling; built-in macOS combined device | ADR 0058 |

## Native technology

C# is the default for all code (ADR 0026). Rust is used for a component only when a measurement shows
managed code cannot meet a real-time or throughput requirement after tuning, or when a native interface
(such as plugin binaries) requires it; it replaces C or C++ for new Bluestone-owned native code. C and C++
appear only as third-party libraries, vendor SDK requirements, or thin ABI shims.

The managed code targets .NET 11 (`net11.0`, ADR 0002). Its CPU minimum (x86-64-v2 on x64; Arm64 minimums in the
[.NET 11 migration report](https://github.com/djflan/Bluestone/issues/112#issuecomment-7440027650), hardware requirements section) applies to the NativeAOT engine
and the JIT-run desktop app alike. The Rust crates set no `target-cpu`, so they do not raise it.

Rust code lives in a Cargo workspace, `src/native/`, one crate per component (`src/native/crates/*`), each
a cdylib with a small, versioned C ABI. `dotnet build` builds the crates a project names
(`src/dotnet/Native.targets`) and copies the library beside the assemblies. The crates and why each is Rust:

- `bluestone_audio` (ADR 0032): audio device output through cpal (Core Audio, WASAPI, ALSA). The device
  callback only copies from a ring, because the measurement showed a .NET collection holding a managed
  callback past its deadline. The render graph stays in C#.
- `bluestone_plugin_host` (ADR 0033): loads VST 3 and CLAP plugin binaries and opens their editors, which
  is ADR 0026's native-interface reason. Only `Bluestone.PluginWorker` loads it, so no plugin code ever
  runs in Bluestone's process. The data plane, supervision, and everything else in plugin hosting stay C#.
- `bluestone_test_plugins`: small VST 3 and CLAP plugins for the tests; not shipped.

## Acceptance scenarios and their tests

| # | Scenario | Tests |
| - | -------- | ----- |
| 1 | Four tracks feed one shared synth with one audio output | `AcceptanceScenarioTests.Scenario1_*` |
| 2 | A track's MIDI effect transforms notes before a synth | `SignalGraphTests.Scenario2_*` |
| 3 | Events a MIDI effect generates reach another track | `SignalGraphTests.Scenario3_*` |
| 4 | Several tracks share one processing chain | `SignalGraphTests.Scenario4_*` |
| 5 | Automation targets MIDI FX, synth, and filter; reordering keeps it | `AcceptanceScenarioTests.Scenario5_*`, `DeviceAndRoutingCommandsTests.Scenario14_*` |
| 6 | A note processor keeps SysEx and controllers | `SignalGraphTests.Scenario6_*` |
| 7 | One preset on several tracks creates independent devices | `DeviceAndRoutingCommandsTests.Scenario7_*`, `ChainPresetSerializerTests` |
| 8 | A track plays an external hardware instrument on its port and channel | `AcceptanceScenarioTests.Scenario8_*` |
| 9 | Audio on an instrument track makes it hybrid without loss | `DeviceAndRoutingCommandsTests.Scenario9_*` |
| 10 | Invalid connections and feedback are detected | `SignalGraphTests.Scenario10_*`, `DeviceAndRoutingCommandsTests.Scenario10_*`, `SignalRoutingValidatorTests` |
| 11–13, 15 | Plugin crash isolation, state recovery, several workers, scanning failure | see [plugin-hosting.md](plugin-hosting.md#acceptance-scenarios) |
| 14 | A moved device keeps its identity and automation; routing is validated | `DeviceAndRoutingCommandsTests.Scenario14_*` |
