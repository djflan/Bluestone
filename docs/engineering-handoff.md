# Engineering handoff and working notes

Engineering notes for whoever continues Bluestone: where things stand, how to build and test, traps already hit,
decisions not to re-decide, the regression net, and what is not verified. Product direction and priorities now live in
[product-vision.md](product-vision.md), [roadmap.md](roadmap.md), and the [Release 1.0 plan](https://github.com/djflan/Bluestone/issues/169) (milestone 1.0). The implemented design is in
[architecture.md](architecture.md), [plugin-hosting.md](plugin-hosting.md), [project-format.md](project-format.md),
and the [ADRs](adr/README.md). Bluestone grew from a MIDI workstation into a DAW in two steps: the routing
architecture (ADRs 0021 to 0029), then the audio engine and plugins (ADRs 0030 to 0035).

> [!IMPORTANT]
> ADR 0041 is the current product direction. This document preserves implementation facts and numbered decisions;
> it does not set product priority. When its old suggested scope conflicts with the product vision or Release 1.0
> slices, follow ADR 0041 and the Release 1.0 plan (issue #169).

## 1. Status

| Area | State |
| ---- | ----- |
| Domain: roles, devices, chains, instruments, connections, mixer, device automation | Done, tested |
| `Bluestone.Signal`: chain runner, built-in devices, signal graph | Done, tested; built-in devices also have live, allocation-free forms (ADR 0035) |
| Routing model, project format 6 and 2→3→4→5→6 migrations, chain presets, commands, inspector | Implemented; see `ProjectSerializerTests`, `Format5To6MigrationTests`, and routing command tests |
| Group tracks: mute/solo reach members, joining routes into the group, folding saved (ADR 0030) | Done, tested; headless UI test |
| Hardware parameter automation: profile parameter maps → CC, RPN, NRPN, SysEx with checksums, thinning, chase (ADR 0031) | Done, tested; not verified on hardware |
| Audio engine: cpal output in Rust, render graph in C# behind a render-ahead ring, WAVE/AIFF clips with SRC and disk streaming, track-owned strips, Effect returns, Group buses, Master chain and meters (ADRs 0032, 0050), clip gain and fades, device-loss fallback, one transport | Existing Core Audio/WASAPI/ASIO evidence is recorded in ADRs 0032/0049; the professional mixer has no physical audio verification recorded here |
| Live input through every device on the live route (built-in, plugin MIDI effects, plugin instruments), live render-ahead queue, plugin delay compensation across the graph (ADR 0035) | Tested sample-accurately for covered paths; low-latency monitoring has known alignment limitations ([#147](https://github.com/djflan/Bluestone/issues/147)). P2b-2 adds graph-source ingress for plugin instruments; macOS software timing and loopback model agreement pass. Physical hardware remains an M1 check. Windows live added latency previously missed its target |
| Engine process: MIDI playback, endpoints, live input and thru, the audio device rendering in the callback, the graph, clips, meters, and the plugin data plane in a NativeAOT C# process with its own protocol and supervisor; depth 1 for the monitored plugin instrument; real-time plugin worker threads (ADRs 0043, 0044) | Done; default on macOS. P2b-2's macOS live-input and BlackHole loopback matrices pass at 48 kHz/128 frames. Windows x64 WinMM live input and WASAPI previously missed the live added-latency target; Windows timing remains P3a. Linux NativeAOT allocation checks passed in a container, not on devices; the engine remains opt-in (`BLUESTONE_ENGINE=1`) on Windows and Linux |
| Third-party plugins: VST 3 and CLAP through a Rust host in the worker; scanning, parameters, state, processing, editors, crash recovery (ADR 0033) | Done; CI runs Rust test plugins on all platforms; installed CLAP processing and Pro-Q 3/Surge XT editors tested on native Windows and macOS |
| Plugin hosting modes: together, by manufacturer, by plugin (default), individually; per-plugin override; crash blast radius and counts (ADR 0034) | Done, tested with real workers |
| Plugin event output: a plugin with an event output replaces the chain's events, in playback and live; instrument sidechains; fail silent (ADR 0056, [#185](https://github.com/djflan/Bluestone/issues/185)) | Done, tested with reference and test plugins on macOS; no third-party plugins, Windows, or Linux; gaps in backlog item 21 |
| UI: Plugins view (rescan, quarantine retry, hosting), dockable/detachable track-owned Mixer console and meter modes, Audio Settings, editor button, group menu, instrument parameter lanes | Focused view-model/UI tests for independent Master selection and Inspector scope passed; Max reviewed the running mixer at 1318×847 (compact) and 1620×1000 (normal), including Master selection and LUFS-S warm-up. The later C2 strip rebuild (insert stack, LED meter rail, gain bar, pan ramp) was reviewed in headless renders with simulated meter data only; physical audio remains unverified |
| Device-centric workspace: design tokens, semantic regions (border rails removed 2026-11-29; fixed, equal side panes), dockable/detachable Browser, multiple follow/lock Device Views with per-view presentation, drag-and-drop insertion and reordering, local layout persistence with monitor recovery (ADR 0036); parallel signal bundle in chains (ADR 0037) | Done; view-model and headless UI tests with frames at 1280×800 and 1920×1080; the real app launched under Xvfb; not checked on real multiple monitors |
| Interaction polish: arranger loop kept while off, clip loops on note and audio clips with Consolidate, format 5 (ADR 0039); ruler drag zoom and scroll, Zoom to Fit/Selection/Loop; drag to replace a device; floating editors that follow the selection, pin, and send keys to Bluestone (ADR 0040) | Done; unit, view-model, and headless UI tests; editor lifecycle and key routing checked on macOS and native Windows ([milestone record](https://github.com/djflan/Bluestone/issues/167)) |
| Design language "Signal & Surface" (formerly "Machined & Precision Milled") ([guide](design-language.md), ADR 0052) and themes (ADR 0053): Slate Studio as `themes/slate-studio.json`, owning every color token, the meter gradients, and the MIDI and peak marker colors, plus identifying metadata (`name`, `description`, `author`); Reset theme | Done; unit tests for the theme store and Display view model, UI tests that every token brush follows its theme color, a guide drift test, and a raw-color lint; colors apply at startup |
| Headless UI tests: Device View, Browser, Racks, Mixer, Track, Routing, Connections, arrangement, piano roll, shortcuts, groups, plugins, mixer console | Done |
| Acceptance scenarios 1–15 | All have tests: tables in [architecture.md](architecture.md#acceptance-scenarios-and-their-tests) and [plugin-hosting.md](plugin-hosting.md#acceptance-scenarios) |
| Rust | Two cdylib crates (`bluestone_audio`, `bluestone_plugin_host`) plus test plugins, each with a measured or native-ABI reason (ADRs 0032, 0033) |

## 2. Build environment

Use the README commands on a machine with the .NET SDK from `global.json` (11.0.100 or a later 11.0 feature band) and
a Rust toolchain (`cargo`; the hosted CI runners have one). `dotnet build` builds the Rust crates through
`src/dotnet/Native.targets` (`cargo build --locked`; after changing Rust dependencies run `cargo build` in
`src/native/` once). Linux needs `libasound2-dev` and `pkg-config`. One test project, one namespace:
`dotnet test --project src/dotnet/Bluestone.Tests.Unit --filter-namespace "Bluestone.Tests.Unit.Signal"`. Rust:
`cargo test`, `cargo fmt --check`, `cargo clippy --all-targets -- -D warnings` in `src/native/`.

- `CoreMidiProviderTests` fail intermittently on macOS under load (real Core MIDI timing; up to three of them in a
  full run while other builds run; they pass alone). CI leaves them out. Not a regression.
- Plugin tests that make a worker call `Environment.FailFast` leave macOS crash reports in
  `~/Library/Logs/DiagnosticReports`. Harmless.
- Tests with installed third-party plugins (`InstalledPluginTests`, `PluginEditorTests`) and the real audio device
  (`AudioDeviceTests`) skip with a reason where those are absent (CI).
- The app cannot start while the Mac's display is asleep (Avalonia: "RenderTimer -6661"). `caffeinate -u -t 60 &`
  wakes it; with the screen locked, screenshots show only the lock screen.
- To look at the UI: `./src/dotnet/Bluestone.Desktop/bin/Debug/net11.0/Bluestone.Desktop path/to/project.bluestone`.

## 3. Analyzer traps already hit (warnings are errors)

- `CA2027` (new in .NET 11): a `Task.Delay` raced in `Task.WhenAny` must be cancelled after the wait; pass a
  token from a `CancellationTokenSource` and cancel it (`WorkerProcess`).
- `CA1832` (new in .NET 11): use `AsSpan()` or `AsMemory()` instead of a range indexer on an array to get a slice.
- `CA2208`: `new ArgumentException(msg, nameof(X))` must name a *parameter of the enclosing method*; `nameof(Property)` is only allowed inside the property's own accessor.
- `CA1711`: an enum member cannot end in `Ex` (`SysEx` became `SystemExclusive`).
- `IDE0005`: unused `using` is an error, including in tests.
- `ImmutableArray<T>` has no `FindIndex`; use a loop. With xUnit, comparing a collection expression to an `ImmutableArray` may need an explicit `Assert.Equal<T>(...)`.
- Positional records that re-declare their properties are awkward; use an explicit constructor (as `ProfileReference` does).
- Style: file-scoped namespaces, braces always, `_camelCase` fields, XML docs only where intent/units/ownership are not obvious, tests named `Subject_Condition_Expectation`. Keep test assertions plain; two bad tests came from over-clever expressions.
- `Bluestone.Domain` may reference only the BCL. Add every new project to `DependencyDirectionTests`.
- `CA1711`: type names cannot end in `Stream` either (the feeds are `ExternalPartFeed`, `SoftwareInstrumentFeed`, `ParameterFeed`).
- `CA1822`: a property returning a static (`=> ChannelOption.All`) must be an initialized auto-property to bind from AXAML.
- Namespaces: in `Bluestone.Tests.Unit`, `Domain.Routing.X` resolves to the test namespace; import `Bluestone.Domain.Routing` instead. In `Bluestone.Application.Plugins`, `Plugins.Protocol.X` resolves to the Application namespace; use `using` aliases.
- `EventOrder.Compare` boxes `EventPhase` (`Enum.CompareTo(object)`); on hot paths compare `(int)phase`.
- `dotnet format` reorders imports after edits; run `dotnet format src/dotnet/Bluestone.slnx` before `--verify-no-changes`.

## 4. Decisions not to re-decide

Where things are: [architecture.md](architecture.md) ("Projects and their references", "Where does this belong?",
"Tracks, devices, and routing") and [plugin-hosting.md](plugin-hosting.md). Code comments cite these decisions by
number ("decision 16 in docs/engineering-handoff.md"), so the numbers never change: amend a decision by adding a new one that
says so.

1. **Role is persisted and reconciled** with content (it cannot be derived for empty/Effect/Group tracks). `Track` never rejects clips because of role. Effect/Group refuse clips; narrowing that would hide content is refused; conversion never discards.
2. **One routing model**: the `SignalConnection` list. Sources: track output, rack output, device tap. Destinations: track/rack input, external-instrument part (port + channel via mapping), or Master. Audio routes are `Output`, `Send`, or advanced `Internal`; the strip and the inspector must both edit this list only.
3. **Chains are first-class**, one owner each, addressed by `DeviceChainId`; a track has at most one chain (optional, so `project with { Sequence = ... }` keeps working).
4. **External instruments are project entities**; the profile is stated once per instrument. There is **no** "external instrument device kind": it would be a second way to express a route.
5. **Passthrough** is by `EventClass`: a device is given only the classes in `Handles`; everything else is merged back in canonical order. Only explicit filter devices drop events (SysEx data must survive note processors).
6. **Processing runs at plan-compile time** for built-in processors (immutable plans stay; the real-time thread only dispatches). Plugins process in workers at runtime. Software-instrument event streams are produced as `SoftwareInstrumentFeed`s; a plugin instrument plays them through the audio engine while audio output is on (decision 29, ADR 0032), and otherwise a `NotAudible` diagnostic says so: never imply support.
7. **Device automation is never MIDI**: it becomes `ParameterChange`s. SMF export reports device lanes it cannot write (SMF204).
8. **Presets are `DevicePreset` templates without ids**, so loading always creates new identities; presets exclude connections (no hardware references).
9. Old `TrackRoute.Transpose` migrates to a **Transpose device** in the track's chain; `Voice` moves onto the connection; `Channel` becomes `ChannelMapping.Force`; one `ExternalInstrument` per distinct (endpoint, profile) pair, including an "Unassigned" one for routes that have settings but no endpoint (the old code kept those).
10. `TrackRendering.Render(track, ppqn, channelOverride)`: the override is the **unique Force channel** of the track's outgoing event connections, else none. This preserves the old "two lanes collide after the channel override" behaviour.
11. **Mute and solo apply to a track's own content** (the old rule: solo overrides mute). Events routed *into* a muted track from a playing one still pass through its chain. Revisit only if the UI needs "mute silences the track's output". Amended for groups by decision 30 (ADR 0030).
12. **Device automation is not signal**: it is rendered for every track, playing or muted, and for project-owned Master-chain lanes, applied to built-in processors at its ticks, and returned as `ParameterFeed`s for every other device. A lane whose device is missing is reported (`AutomationTargetMissing`) and kept.
    Track and Master fader/pan automation hold the first value before the first breakpoint. Automated blocks must retain their final applied stereo gains, including pan and mute, for manual gain handoff across graph snapshots. Elapsed points are located with a binary search; seeking and in-block loop wraps reset the cursors without allocation or locks.
13. **At compile time, a plugin MIDI effect runs in its own worker (ADR 0028)**: a `RenderEvents` request runs a fresh copy from the project's stored state and parameters over the timeline (sample frames on the tempo map), and its output replaces the chain's events of every class (ADR 0056). If its worker is gone, hung, or failing, it puts out nothing and releases what it sounded, with a diagnostic; only bypass passes events through (decided in [#185](https://github.com/djflan/Bluestone/issues/185), amending ADR 0028). Events it cannot be sent (banked program changes, SysEx over the limit) are dropped with a diagnostic. An unknown device always passes events through, with a diagnostic. An instrument without an in-process processor takes its `Handles` classes out of the chain (this matches `SignalPresence.Through`); SysEx and other unhandled classes go on to the track's connections.
14. **The evaluator never fails on bad routing.** It leaves out every connection named in a validator error, reports it (`InvalidConnection`), and as a backstop drops any connection that still closes a loop during topological ordering (`Feedback`). Audio connections are validated and reported here but followed by the audio engine's render graph (ADR 0032).
15. **"Not routed"** is reported for a playing track with no outgoing event connection (from the track or any point inside its chain) and no instrument in its chain, whatever its content, like the old compiler. With an instrument but no connection, it is reported only when events remain after the chain (for example SysEx the instrument does not handle). A tap on a chain whose owning track is gone is left out and reported (it can never run).
16. **Arpeggiator phrases are anchored at the first note** played while nothing is held, including after a gap shorter than a step; then they step every rate interval while anything is held, so every phrase sounds (a legato note, starting exactly where the last one ends, continues the phrase). Held pitches are deduplicated and played lowest first; generated notes take the source note's channel, velocities and ordering key, and an `EventId` derived from the source note's ID and the step's tick. Output, IDs included, is identical across evaluations and whether processed in one block or many (tested).
17. **Language policy (owner, 2026-10-10; ADR 0026).** C#/.NET is the default for all code. Rust is the choice for performance-critical or native sections, and replaces C/C++ for new Bluestone-owned native code; C/C++ only for third-party libraries, vendor SDK requirements, and thin ABI shims. Rust today: the audio device callback (measured, ADR 0032) and the plugin host (native ABI, ADR 0033); the plugin data plane stayed C#. Each Rust component needs a stated reason (a measurement or a native ABI constraint) and a small versioned C ABI to .NET (ADR 0026), and Rust must not become a second application language.
18. **The inspector's fields are a view of the routing model** (`TrackOutputs`): the instrument is reused per (endpoint,
    profile); the primary connection is the track's first event connection to an external instrument (its channel
    filter is kept); transposition lives in the chain's first Transpose device, added at the end when needed, and is
    only rewritten when it changes. Format 3 migration goes through the same `Write`.
19. **Plan order and slots**: parts are ordered by source track (taps count as their chain's track, racks last), then
    connection order; each distinct available endpoint is a slot in that order. The compiler sorts by
    (tick, phase, origin, sequence, part). Voice selection is an initial event (origin = source track index, or -1 for
    a rack; sequence -1) on the forced channel, else the source track's first channel mapped by the connection, else 1.
20. **"Not routed"** at plan level is also reported for a playing track whose only external parts are unavailable, unless
    it has a software instrument or another event destination.
21. **Live notes** (audition, thru, on-screen keyboard, metronome, instrument setup) follow the nearest playable
    instrument through connections (breadth-first), with the last forced channel and the Transpose devices on the way.
    Since ADR 0035 every device on the way that consumes events is a live stage, plugin MIDI effects included, and a
    plugin instrument in a chain ends the route. Since ADR 0037 the route fans out instead: every plugin instrument in the
    chain and every usable external port reached is played, each with the stages in front of it.
22. **Edits that add a routing error are refused** (`CommandRefusedException`, shown as a message by
    `MainViewModel.Execute`): device moves, bypass, inserts, connections, instrument and mixer edits, role changes,
    adding audio, and inspector output edits. Events that would land inside an audio clip are refused; a recording
    that hits this keeps its take and says why it was not added.
23. **Connection IDs are unique** in `Project` (a file listing one twice is a format error).
24. **Plugin devices** have definition IDs `plugin:<format>:<module>/<plugin>`; available plugins join the catalog as
    data with the parameters their worker reports. State is captured into the project before every save (not on
    autosave). Removing a device stops its worker. Arrangement whole-chain replacement first captures outgoing
    plugins' live state with `PluginDeviceHost.CaptureForUndoAsync`; `EditHistory.Execute` applies that command as
    undo preparation, atomically with replacement and without another undo step or notification. A failed/no-op edit
    discards preparation; undo-only capture must not update the host's last-applied value cache, or a later sync could
    overwrite surviving live settings after a refused edit. Pending drops also check `ProjectSession.Generation`
    (document loads, not saved IDs), their target chain, current plugin availability, and the staged instance's running
    state immediately before committing. Undo capture holds the host lifecycle gate, waiting for in-flight rate
    recreation rather than missing temporarily removed outgoing instances, and includes the last recoverable snapshot
    of an outgoing plugin that is already unavailable.
25. **Undo merging** is opt-in per command: `IProjectCommand.MergeKey`. Consecutive commands with the same key within
    `EditHistory.MergeWindow` (1 s, measured with an injectable `TimeProvider`) replace the top undo step's result and
    keep its "before" state. Undo, redo, and reset end the run. Keys: `parameter:{device}:{parameter}`,
    `gain:{channel}`, `pan:{channel}`, `master-gain`, `send:{channel}:{target}`, `clip-gain:{clip}`, `clip-fades:{clip}`.
26. **`MainViewModel.RefreshAsync` coalesces**: a refresh asked for while one runs sets a flag and the running one goes
    round once more. (It used to re-post itself, which spins the UI queue, and overflows the stack with an inline
    test dispatcher.) `PlaybackController` evaluates the graph on the thread pool only when a device will be rendered
    out of process, so refreshes without plugin MIDI effects keep their old synchronous behaviour.
27. **Scope of the audio and plugin work (owner, 2026-10-11).** The audio engine, VST 3 and CLAP plugins, plugin
    rescanning, group tracks, hardware parameter automation, the mixer console, more headless UI tests, live input
    through plugins and built-in devices, plugin delay compensation, and hosting modes (ADRs 0030 to 0035). MIDI
    2.0/UMP, MPE, the visual node graph, and feedback routing stay out of scope.
28. **VST 3 first, then CLAP**, tested with installed plugins and open-source CLAP plugins installed locally (never
    vendored). The native host is Rust and loads only in the worker (ADR 0033).
29. **Audio output is Rust (cpal); the render graph is C#.** The callback was built in C# first and measured: .NET GC
    pauses missed deadlines, so only the device callback moved to Rust, copying from a ring a .NET thread fills ahead
    (ADR 0032). Live input shrinks the ring (ADR 0035).
30. **A group's mute and solo reach its members** (amends decision 11 for groups; ADR 0030).
31. **"Sandboxing" means crash isolation with hosting modes** (as Bitwig Studio uses the word), not operating-system
    containment; plugins keep network and file access (ADR 0034).
32. **Hardware parameters are automation targets** through profile parameter maps; still no "external instrument
    device kind" (decision 4; ADR 0031).
33. **New project data is additive optional fields in format 4** (group folding, parked connections, instrument
    automation targets, sends, clip gain and fades): no version bump, files without them are unchanged.
34. **Format 5 separates a loop's range from whether it loops** (ADR 0039): disabling a loop never deletes it, and
    format 4 files migrate as enabled arranger loops. Clip-loop repeats are produced at plan time, never on the
    real-time thread, within a per-clip and per-sequence event bound; edits beyond it are refused, not truncated.
35. **Usability-pass product decisions (owner, 2026-11-27).** Answers to the questions from a musician-advocate
    usability pass of `main` at `bc50b70`. The first-session audio choices are implemented; the remaining work and
    deferred decisions are recorded in §7, item 17.
    - **Metronome:** the implemented default click is audio rendered through Master, so it sounds in a plugin-only
      project when audio and Master are audible. MIDI-click options (port, notes, channel) are deferred.
    - **First launch:** Bluestone starts the system default audio output on a clean install. Saved host/device choices
      and a saved choice to keep audio off remain authoritative.
    - **MIDI import:** dropping a `.mid` file or choosing **File ▸ Import MIDI** adds its contents to the current
      project. Replacing the project is only the explicit **File ▸ Import MIDI ▸ Replace Project**.
    - **Hardware in the Browser:** not added ahead of the unified hardware device ([roadmap](roadmap.md#2-hardware-as-a-first-class-device));
      no placeholder "External MIDI instrument" item.
    - **Plugin parameters:** show the plugin's own value text. Use the parameter page a plugin exposes when it has
      one (for example CLAP remote controls), else plugin order. Users can choose and arrange the parameters shown,
      saved per plugin.
    - **README mixer screenshot:** a staged mockup is acceptable until a real session with many channels can be
      captured, then it is replaced.
    - **Built-in instruments:** a few very basic ones, in line with [roadmap §4](roadmap.md#4-a-small-complete-native-device-contract).
    - **Audio Units:** undecided and out of scope for now.
    - **Track input and arming work like Bitwig Studio:** each track chooses its own note input, several tracks can be
      armed at once, and input monitoring follows arm by default. Check the details against Bitwig's documentation when
      designing.
    - **Recording preferences** (input, thru, metronome, count-in, take mode) are app-wide settings that persist
      across launches, unless a compelling per-project case appears.
36. **One engine graph (owner, 2026-12-06; [ADR 0057](adr/0057-single-engine-graph.md)).** At the P2e
    engine cutover this reverses decisions 6 and 13 for arrangement playback: clip sources feed raw events and
    chase through the same runtime device instances as live input; export renders that graph with isolated
    instances. Plan preparation still owns source data, ordering, topology and validation. The current
    implementation and the frozen in-process path retain decisions 6 and 13 until their respective cutovers.

## 5. Regression net

Format 3 projects must play and export exactly as they did before the routing model (ADR 0023) replaced per-track routes. `Format3EquivalenceTests` asserts this through the current pipeline (format 4 migration, signal graph, routing preparation, compiler). The expected values were frozen from the old pipeline (resolve routes, `PlaybackRouting.Prepare`, compile), with every endpoint present except `gone-*` (missing) and `old-*` (present as `new-*` with the same name, so bound by name), profiles from `Bluestone.Desktop/Profiles` plus the Generic XG profile kept as a test fixture in `Infrastructure/Fixtures/Profiles` (no longer shipped):

| Fixture | Playback hash | SMF export hash | Slots | Plan events |
| ------- | ------------- | --------------- | ----- | ----------- |
| `format3-routing-full` | `2F73C9A155441A5E` | `BAD8DAA4476B28E9` | 3 | 158 |
| `format3-canon` | `1B5E6E6E27359652` | `6F9AA00B419CABFC` | 3 | 1407 |

Hash = `PlanDump.Hash(PlanDump.PlaybackStream(plan))` / `ExportStream`. Old diagnostics for `format3-routing-full`: Orphan, Settings only, Unrouted are "not routed"; Pad has 1 clip event replaced by automation and 1 lane dropped after the channel override. `MidiOneOutputGoldenTests` and `PlanEquivalenceTests` (format 2 fixtures) must stay green unchanged. The fixtures live in `src/dotnet/Bluestone.Tests.Unit/Infrastructure/Fixtures/` and must never be regenerated.

The engine-graph migration (epic #208) is checked against the P2a parity goldens
(`src/dotnet/Bluestone.Tests.Integration/Engine/Goldens/`). Their format, comparison classes and known expected
changes are documented in `Golden.cs`. Re-record them only in a reviewed diff (`BLUESTONE_GOLDENS=record`).

Ordering that must be preserved: plan events sort by `(tick, EventPhase, source track index, index within source)`; initial voice events use negative indexes so they precede the track's events in the same phase; split SysEx joining is per source track.

## 6. Not verified

- Real MIDI hardware and a profile parameter map against a hardware instrument; Windows MIDI input timing is measured only through a Windows MIDI Services software loopback.
- Audio output heard on Windows and Linux (Windows WASAPI callbacks run but output was not listened to; ASIO was measured in a local build and is currently excluded from standard builds); unplugging a real device (device loss is tested with a test backend).
- Linux ALSA sequencer, audio and engine timing on native devices: the 2026-11-23 WSL2 container had no ALSA sequencer or audio device. Loaded dispatch and a 64-frame reference plugin worker missed targets there; see ADR 0043 for limits and results, and [issue 117](https://github.com/djflan/Bluestone/issues/117) for the native Linux follow-up.
- Plugin editors on Linux and hand-checking Windows editor resize/focus/multi-monitor behavior; Windows editor lifecycle, follow/pin, and key-routing tests pass with installed plugins.
- ASIO on an external audio interface: the installed Realtek ASIO driver was exercised, but the RME MADIface was not connected; the acoustic round trip is unmeasured.
- Plugin event output (ADR 0056) with third-party plugins: Scaler 3, Melody Sauce 3, or any third-party MIDI effect;
  only reference and test plugins were used, on macOS only. Third-party
  plugins live and delay-compensated through the audio engine on a real device (reference and test plugins only).
- The acoustic round trip of live input (no loopback recording); measured numbers include the device's reported
  output latency.
- The Plugins view and Audio Settings were not looked at by eye: the app was launched as a smoke test with the screen
  locked. Headless UI tests cover the workflows and save frames.
- Max reviewed the track-owned professional mixer in the running app at 1318×847 (compact) and 1620×1000 (normal),
  including independent Master selection and Inspector scope, LUFS-S warm-up, and the since-removed Bar/Round meter
  presentation. This was a no-signal UI review only; physical audio remains unverified.
- The Identity R6 redesign (the theme then called Machined, then Dark Sodalite, now Slate Studio; rebuilt mixer strip and Device View, bottom transport bar, signal gradient
  editor) was verified headless only: Avalonia UI tests with simulated meter data, rendered at 1040×700 and 1440×900.
  The screen was locked, so there was no capture of the running app. It has not been checked with real-time audio, on
  HiDPI or GPU rendering, or with a screen reader.
- LED motion on `a34f9b7` was checked with manual-clock headless tests, not hardware: application clock ticks and
  the Out meter's ladder draw reported 0 managed B; animated gain draws matched their at-rest allocation baseline.
  Key and MIDI offscreen draws allocated backend bytes. This does not establish zero allocation for all rendering,
  or verify the real frame-request/compositor path, hardware timing, or macOS/Windows system-preference reads
  (ADR 0043). The ladder's first fade after a gradient change now also measures 0 managed B (its glow steps are
  prebuilt with its colors; the clip lamp's cached step brushes are warmed by the test's first pass, so that part is
  not proven). If a system reduce-motion read fails, LEDs reduce motion and a warning is traced
  once; that failure path is not exercised by a test.
- The Settings popover, color picker, and toolbar selected states on the `9f2d092` tree were verified headless only:
  Avalonia UI tests plus real-control renders at 1040 and 1440 wide. The live app was not captured (macOS
  Accessibility and Screen Recording permissions were missing), and the user waived final UI approval for this
  change. Not checked on HiDPI or GPU rendering or with a screen reader.

## 7. Unresolved implementation backlog

This is the backlog captured before ADR 0041 redefined the product direction. It remains useful as an inventory of
known gaps, but it is not priority order. Use the [Release 1.0 plan](https://github.com/djflan/Bluestone/issues/169) and its slice issues for execution order and acceptance gates.
The [platform support policy](platform-support.md) is authoritative for Tier 2 Linux commitments and its linked
follow-ups.

- **Immediate MIDI across Stop and Seek:** Panic drops immediate note-ons given before it (#222), but Stop and Seek
  still apply before earlier immediate sends, so a note queued just before them can sound after their release sweep.
  Tracked in [#230](https://github.com/djflan/Bluestone/issues/230). A non-note immediate message given at the same
  moment as a Panic (for example a sustain-on) is still sent after the sweep, which matches the controller's state.
- **P2a parity goldens ([#211](https://github.com/djflan/Bluestone/issues/211)):**
  - The plugin-source → external-output goldens can fail spuriously if a test render stalls for more than 250 ms
    while a source note is held: the engine route's silent-source release runs on the wall clock. This is deferred
    to P2b-1 ([#212](https://github.com/djflan/Bluestone/issues/212)), which removes that pump.
  - External `out` lines record no dispatch time (format v1). P2b-3
    ([#214](https://github.com/djflan/Bluestone/issues/214)) defines v2 due times.
  - Audio hashes are exact only on the platform that recorded them.
  - The Arpeggiator one-frame offset at depth 2 is [#234](https://github.com/djflan/Bluestone/issues/234).
- **P1b MIDI output lease hardware validation ([#210](https://github.com/djflan/Bluestone/issues/210)):** software
  tests prove forwarded close/release ordering through `Local.Send`, not physical delivery. Hardware endpoint timing,
  unplug/reconnect, and stuck-note behavior remain unverified; software-only results are preliminary for these checks.
- **Audio input clocking ([ADR 0058](adr/0058-audio-input-clocking-and-drift.md)):** design only; capture, the
  capture ring, the drift guard, ABI 5 and the macOS combined device are built in Slice 2
  ([#172](https://github.com/djflan/Bluestone/issues/172)). Deferred beyond that: resampling between independent
  clocks, Linux combined devices, and any input-clocked block driver (needs a new ADR); a per-device recording
  offset belongs to the recording slice.

1. **Audio engine:** importing audio files as clips (today they come only from project files), audio input and recording, compressed formats (FLAC, MP3, Ogg), send and fader automation,
   real-device timing and recovery verification on Windows.
   The Windows reference-plugin pipeline has missed the zero-miss target at 64 frames even without app pressure, and
   intermittently at 128 frames under simulated app pressure; investigate on a controlled machine in
   [#155](https://github.com/djflan/Bluestone/issues/155). The 64-frame gap was already recorded in the
   [hardware test plan](hardware-test-plan.md#windows-software-backed-verification-2026-11-04). The engine playback
   probe's period and callback-count estimate now use the negotiated device buffer, not the requested buffer. A
   10-second NativeAOT playback run on this workstation's Realtek WASAPI device negotiated 480 frames and passed
   without reported late callbacks, xruns, gaps, render faults, or failed plugin blocks (four runs, including
   simulated app pressure; maximum render 0.18–0.37 ms). The Realtek ASIO driver negotiated 960 frames and passed one
   10-second simulated-app-pressure run (0.28 ms maximum render); it is not a low-latency interface. A 20-second
   live-plugin probe at Realtek WASAPI Automatic under simulated app pressure aborted after the reference instrument
   reported three live deadline misses; this needs controlled diagnosis. The Fireface UFX III was unavailable, so
   real 64/128-frame device timing and acoustic/loopback evidence remain unverified. Run engine timing probes with
   the NativeAOT engine, not the JIT fallback, to avoid JIT startup dominating render maxima. Exact callback-size
   distributions, synchronized final counter snapshots, and measured-window render maxima are not implemented;
   callback-count estimates and lifetime maxima are not proof of zero missing callbacks or stable live depth 1.
   The playback probe checks initial/final stream equality only; transient fallback that recovers between snapshots
   also needs stronger evidence before qualification. The original 128-frame full-suite `CollectBudgetTests` failures
   remain unattributed: the revised test checks `Render` wall time, not worker wait or physical timing; one loaded
   fixture callback recorded 2.50 ms total across three `TryCollect` calls. Since `HostBlockExchange.TryCollect`
   re-anchors the relative remainder from `CollectBudget.Bound`, that sample cannot separate spinning from preemption;
   a possible overrun at the handoff is unconfirmed ([#205](https://github.com/djflan/Bluestone/issues/205)).
2. **Plugins:** editors verified on Linux, embedded (not floating) editors, second-architecture workers
   (Rosetta), SysEx to native plugins, note expressions, a protocol message for a worker-side idle-handler failure
   (today it is logged to standard error and that instance's notifications stop). The full list is in
   [plugin-hosting.md](plugin-hosting.md#not-done). The existing custom-drawn editor-header buttons still need
   keyboard and screen-reader access; the matching device-panel controls and global keyboard MIDI transport control
   are accessible ([ADR 0048](adr/0048-plugin-editor-window-header.md)). Linux editor hosting, focus, and keyboard
   input limitations remain deferred; see the [platform support policy](platform-support.md#current-linux-follow-ups)
   for the tracked follow-ups and technical details. Linux desktop notes pressed during a pending Caps Lock state
   read are reported and discarded rather than recorded with incorrect timing; an event-time Caps Lock observation
   is needed to preserve them. A plugin worker whose DSP stops advancing can leave route retirement pending
   indefinitely while control pings continue; release `PluginError` diagnostics also need verification. Bounded
   failure handling and diagnostics are tracked in [#225](https://github.com/djflan/Bluestone/issues/225).
3. **Tier 2 Linux validation:** proportionate compatibility checks on Ubuntu 24.04 LTS with GNOME Wayland and
   XWayland, including native ALSA device, MIDI, and timing evidence on x86-64 and AArch64 where available. The
   default PipeWire route is not yet qualified; editor, input, and reduced-motion follow-ups remain listed in the
   [platform support policy](platform-support.md#current-linux-follow-ups). These are best-effort and are not routine
   Tier 1 release gates.
4. **Linux release packaging:** release-job decoupling is delivered: a Linux artifact build failure does not block
   release publishing, and omitted Linux artifacts are reported. A bounded startup smoke check of a Linux package
   on the Ubuntu 24.04 GNOME Wayland + XWayland reference environment remains a possible follow-up; it is not
   implemented here and would establish startup only, not native hardware, default PipeWire, timing, or performance
   compatibility.
5. **Interaction polish follow-ups**
   ([deferred work](https://github.com/djflan/Bluestone/issues/167)): Windows key routing on non-US layouts,
   arranger loops shorter than one audio block, ghost repeats in the piano roll, audio repeat markers under tempo
   changes, per-clip loop crossfades, and remembered editor geometry.
6. **Groups:** drag and drop into a group; a folded group's lane summarizing its members' clips.
7. **Out of scope by decision 27:** MIDI 2.0/UMP, MPE, visual node-graph editing, feedback routing.
8. **Device-centric workspace (ADR 0036, 0037), next steps:** live input fanning out to every instrument of a
   layered chain; plugin preset browsing and remote-parameter pages in the compact plugin panel (the host protocol
   exposes neither yet); a stable per-note ID in the domain for expressive notes; container devices with child-chain
   slots shown inline in the Device View; declarative third-party panel layouts and optional custom Avalonia editors;
   base versus modulated parameter values and control-rate modulators; optional auto-collapse of panels; samples
   and presets in the Browser once there is an index; drag from the Browser onto a track or the arranger;
   keyboard reordering of devices; and verifying detached windows and monitor recovery on real multi-monitor setups.
   Nested effect chains with their own pre-fader and post-fader sections are also a deferred direction, not part of the
   current chain contract or the Out boundary recorded in ADR 0055. The metronome currently joins after the Master
   chain and its input meter, so neither includes the click; deciding whether to route it through the chain is deferred.
   With low-latency monitoring on, a stored Master chain can cause other playback paths to lose compensation. Playback
   mixed with live audio before branching to paths of different latencies can also be misaligned between those branches.
   Offline probes reproduced both pre-existing issues; hardware behavior has not been measured. The requested monitoring
   modes and a safe compensation design are tracked in [#147](https://github.com/djflan/Bluestone/issues/147).
7. **Professional mixer (ADR 0050, PR #95), deferred or not built:** per-strip width and spectrum analysis views
   (they need analysis DSP; collapsed must mean no analysis runs and no reserved space);
   Ctrl+Left/Right jumps between strips; arming MIDI-only tracks from the mixer and reviewing MIDI-only mute and solo
   behavior; an automatic pre/post send mode; a console-level LUFS-S
   warming-up status (only Master announces it); the full-height strip at the default docked height (the 330 px
   detail region puts the strips below `Mixer.RoomyStripHeight`, 360 px, so the fader zone shrinks; the meter is held
   to at least `Mixer.TightRailsHeight`, 72 px, checked at 1440×900);
   undo merging for continuous gestures that does not rely on a 1 s time window; the bx_console AMEK 9099 parameter
   mapping (needs verified parameter IDs and a normalized-to-dB conversion); and tests for the send knob's wheel,
   modifier-chord and disabled-automation handling and the Master clip-reset button. Also deferred and not yet
   verified: Copilot review of PR #95 flagged that device-parameter automation may not be chased to its value at the
   new position on play, seek, or loop wrap. Master-chain lanes use the same `ParameterChange` schedule as track
   device lanes, so any fix belongs to that shared path.
8. **Playback responsiveness and loop wraps (branch `team/playback-responsiveness`), deferred or not built:**
   - Plugin note events are dropped silently when a plugin block arrives late or is withdrawn
     (`HostBlockExchange` withdraw path, `PluginBlockPipeline` Busy submit). Design: a `TryCollect` Withdrawn
     status (a contract change; check it against ADR 0044 first), a per-slot event history, and undelivered events
     carried into the next block at offset 0, with overflow counted in `InputEventsDropped`.
   - The render-ahead `heardIn` estimate in `AudioOutput` has an error that skews audio against the timeline; the
     loop-aware follow (ADR 0032) now tolerates the skew at the wrap but does not remove it.
   - Every mixer or device parameter edit still runs a full sync and plan reload. Not built: a parameter fast path
     (no Prepare/Compile/Load for pure parameter edits) and removing the second `SyncTracks` after a refresh (it
     needs a "nothing changed" signal from `PlaybackController`). Plugin-editor edits (`PluginDeviceHost.RecordEdits`)
     also sync once per batch.
   - A synthetic unpaced cursor drag still takes about 190 ms from select to inspector with 2 LCD updates/s, and
     select to inspector in engine mode did not improve.
   - Between a reload in the pending-wrap window and the wrap, `PlaybackEngine.Position` reads the loop end rather
     than the tick before it. Cosmetic.
   - Engine mode stays opt-in on Windows and Linux (ADR 0047); both modes share `PlaybackEngine` and showed the same
     lag and loop behavior.
   - Not verified on hardware: MIDI output staying in the loop (the MIDI loopback received nothing), macOS and
     Linux, and an audible check that notes are continuous at the wrap.
9. **Identity R6 (branch `feature/identity-r6`), deferred or not built.** R6 supersedes the earlier ladder-LED and
   focus-lighting backlog (recessed wells, junction ladders, and exponential glows in custom-drawn controls are built).
   - The mixer's monitor key: the model has no monitor state.
   - The Quantize, Timebase, and Snap toolbar fields and the Arrange/Mix/Edit switch from the mockup.
   - The device preset field.
   - Device display wells (wave, EQ curve, filter): no data drives them yet.
   - The track header's level line: tracks have no volume to show.
   - Track header height: 66 px in the mockup, about 50 px today.
   - Still open from the earlier identity work: theme presets (Studio Blue, Amber, Mono), which need `DynamicResource`
     plumbing, and a user glow-intensity setting. The top bar's transport lamps, beat bars, and workspace toggles now
     throw `Theme/LedLight` light (issue #148); the legacy `GutterPanel.transport` styles still use Avalonia's blur
     (`DropShadowEffect`, `Theme/GlowEffects`).
10. **LED motion verification (ADRs 0037, 0043, 0050):** measure the real
    `TopLevel.RequestAnimationFrame`/compositor path and hardware timing, and verify macOS `NSWorkspace` Reduce
    motion and Windows client-area animation preference reads. These preferences refresh at startup and
    main-window activation, not through continuous system-change notifications. Current allocation evidence is manual-clock,
    headless/offscreen only, with the limits recorded in §6 and ADR 0043.
11. **Indicator colors and Settings popover (ADR 0051), not yet verified:** a running-app review of the popover,
    color picker, and toolbar selected states at compact and normal sizes, on HiDPI, and with a screen reader; a
    test for the `SystemMotion` failure path (reduce motion and trace once); and a test that a display-settings
    save failure reaches Messages (`MainViewModel` → `AddMessage`). Only the `SaveFailed` event is tested.
12. **Settings popover and LED follow-ups (from the ADR 0051 sign-offs), deferred:**
    - Product question: Space and the other single-key transport shortcuts do nothing while Settings is open (by
      design since the panel existed); decide whether transport keys should pass through.
    - Enter does not activate some focused buttons (already on `main`); Tab leaving Settings closes it without an
      announcement; opening and closing Settings moves focus as if by Tab, so focus rings show after mouse use.
    - The color picker can stay open without keyboard focus, so Escape does not close it until it is clicked; at
      wide sizes it overhangs the popover; its swatches show no selected state and are flatter than the picked P1.
    - The Display page icon matches Audio's; the "0%" readout uses the accent color; the Play glow is clipped on the
      left (already on `main`).
    - Tests still wanted: a `LedFade` detach or retarget mid-fade, the picker consuming its own clicks, and the
      search-box focus fallback.
13. **.NET 11 migration (#112), deferred or not verified** (details in the [migration report](https://github.com/djflan/Bluestone/issues/112#issuecomment-7440027650)):
    - The engine GC probe (at least 300 s, 1 ms gate, 0 allocations, 0 JIT-compiled methods) on a physical Mac on
      the migrated commit. Not run: no Mac was reachable. The owner accepted proceeding without it on 2026-11-24, so
      it is a follow-up, not a merge gate; the startup compaction's 4-of-4 result is from experiment builds only.
    - The Windows Arm64 minimum: Microsoft's breaking-change page says armv8.0-a, its runtime What's-new page says
      armv8.0-a + LSE. Bluestone states the stricter one. Recheck both pages and update the README and the report
      when they agree.
    - `osx-x64` and `win-arm64`: launched only on hosted CI runners (`--check-allocations`, run 45520109671,
      0 bytes); no physical hardware or timing.
    - The desktop app has not been launched on any of the six RIDs; CI only publishes it.
    - Native Linux timing on either runtime ([issue 117](https://github.com/djflan/Bluestone/issues/117)).
    - Same-time MIDI ordering and the first-due startup error. Both appear on .NET 10 and .NET 11, so they are not
      migration regressions; they are tracked separately.
    - The Windows .NET 10 engine's GC pauses (about 312 KB promoted per gen0 collection, 1.3–3.1 ms pauses) are
      unexplained. .NET 11 does not show them, so they no longer block anything, but they return on a rollback.
    - Physical MIDI and audio devices and third-party plugins on .NET 11.
    - Desktop memory: on a Mac, a JIT-run probe process committed more GC memory on .NET 11 (329–371 MB against
      189 MB). Not compared on the migrated commit; measure the desktop app on both runtimes.
    - Targeted checks for .NET 11 behavior changes: signal-gradient positions finer than 0.001 can round to a
      different label, and Unix engine and worker pipes now use mode 0600. Neither has a dedicated test.
    - BenchmarkDotNet is `0.16.0-preview.1`; move to a stable release with .NET 11 support when one ships.
    - Optional: assert that NativeAOT publish logs contain "Generating native code", so a silent fallback to a JIT
      build fails CI.
14. **Device View sizing (branch `team/device-view-fit`), deferred or not verified:** minimal Ableton/Bitwig-style
    device headers and a continuous rack surface instead of separately boxed cards (next, needs a direction pick);
    magnetic or release-snap resizing of detached Device View windows (only an explicit "Fit window to device chain"
    action exists); compact/normal/expanded size modes (rejected for now in favor of one fixed height); a
    selected-device detail shelf; resizing plugin vendor editors. Not verified: native macOS window chrome, live
    drag in the running app, and Fit on a physically scaled (150%) Windows or Linux display. Final screenshots came
    from the headless Avalonia renderer.
14. **Typography and compact workspace verification:** review the fixed fonts and revised empty state in the running
    app at compact and normal sizes, including populated and active states, keyboard focus, and a screen reader.
    The user accepted proceeding without those live checks. Status text also has low contrast against its background.
    At extremely narrow center widths, the mixer heading can overlap the meter-mode selector; whether the font change
    caused or worsened this has not been established.
15. **LED glow (PR for branch `feature/led-glow`), deferred or not built:**
    - A gradient edit or glow-strength change re-bakes every meter light sprite on the next frame: measured at about
      15–21 ms for 12 mixer meters (Release, Apple silicon, headless), so one dropped frame per change. Each 5% step of
      the strength slider also saves the settings file. Bake one sprite per color and scale it, bake lazily, and hold
      the save until the drag ends, like the gradient preview does.
    - The light sprite cache is keyed by exact cell color, so each new meter height adds sprites until the next
      gradient or glow change (estimated tens of MB after many resizes; not measured). Quantize the color key or let
      each control own its sprites.
    - The shared bloom cache grows by one small brush per MIDI color tried until the next glow change.
    - Retired light sprites are dropped, not disposed: a frame on the render thread may still draw them, so their native
      image memory is released by the finalizer, not deterministically. Reference-counted retirement (or fewer bakes,
      above) would fix it.
    - With glow off, the gradient editor's selected-stop glow goes too (its accent rim remains). The selected device
      card's halo and the color wheel's thumb halo ignore the setting by design.
    - Tests: no allocation test with glow off or at a strength other than 100%, and no UI test that the strength
      slider is disabled while glow is off.
    - Not measured: drawing cost on a slower or integrated GPU, or HiDPI beyond the 2x headless frames.
16. **Design language and themes (ADRs 0052, 0053), deferred or not built.** The known gaps listed in
    [design-language.md](design-language.md#18-known-gaps), for a follow-up material UI change:
    - Contrast below the guide's floor: `Text.Muted` on every surface (3.1–3.9:1; 2.6:1 on `Surface.Overlay`),
      including the console's 7.5–8.5 pt captions; `Key.LitInk` on the record key's top face stop (4.1:1); `State.Error`
      on `State.ErrorSurface` (3.8:1). `Track.Offline` passes only as an icon.
    - Focus: the default focus ring is 1 px of `Accent.Hover`, about 1.1:1 on aqua-rimmed controls; `Shadow.Focus` is a
      blue that isn't `State.Focus`.
    - Colors outside the theme: fixed colors in the knob cap and face (`ArcKnobPaint`), the fader body
      (`ConsoleFader`), the timeline, the time grid, the piano roll, and the shortcut sheet, and the other sites
      allowlisted in `RawColorLintTests`, don't follow a theme until they move to tokens.
    - The armed track key glows through `Shadow.RecordGlow`, which ignores the LED glow setting.
    - Hit targets: the mixer's M, S, and arm keys are 15 px with 1 px spacing (WCAG 2.5.8). Knobs have no typed entry.
    - Motion: style transitions hard-code their durations instead of `Motion.Fast`/`Motion.Normal` and ignore reduced
      motion; only LEDs honor it.
    - Off-ramp font sizes (11.5, 10.5, 8.5) and raw layout sizes in `MainWindow.axaml` (about 220) and
      `Theme/Bluestone.axaml` (about 350).
    - Naming: `Key.Accent.*` is blue, not the accent; the transport's loop toggle (aqua) and `Key.Cycle` (gold)
      differ; component tokens repeat hex values instead of referring to base tokens.
    - `Colour*` identifiers (`ColourPicker`, `LedColours`, `MidiColour`, …) to rename to US English.
    - Themes: no theme picker, live switching (`DynamicResource`), import or export, or Light and Midtoned themes.
      The theme file is Bluestone's; hand editing is unsupported (owner decision). `themes/slate-studio.json` includes
      identifying metadata (`name`, `description`, `author`) and a generated Settings-warning `about` field; these are
      metadata, not display controls. A `variant` other than `dark` in the file applies but is untested.
    - Escape while the Reset theme confirmation is open closes Settings (window-level handling in
      `MainWindow.Settings.cs`) rather than only the question; nothing is reset.
    - The raw-color lint doesn't catch named colors (`Colors.White`, `Brushes.Black`) in code.
    - Gradients and the MIDI color saved in `display-settings.json` by earlier builds aren't carried into the theme
      (owner decision: the shipped defaults equal the maintainer's saved values).
17. **Usability pass (2026-11-27, decision 35):**
    - **Implemented:** the audio metronome/count-in click is routed through Master; a clean first launch starts on the
      system default output. Saved host/device choices and a saved audio-off setting remain authoritative.
    - **Known limitation:** if the first heard audio block arrives more than 200 ms after the scheduled first count-in
      click, that click may be missed. Automated late-block coverage is synthetic; physical startup timing is unverified.
    - **Not built (decided):** MIDI import that adds to the project, with **Replace Project** as the explicit command;
      plugin value text, exposed parameter pages, and
      per-plugin parameter choice; Arpeggiator value labels (Rate as note values, Pattern by name, Gate as 0–100%);
      Bitwig-style per-track input, multi-arm, and arm-following monitoring; recording preferences persisted as app-wide
      settings (per project only if a compelling case appears); a few basic built-in instruments.
    - **Deferred by decision:** MIDI-click options (output port, notes, and channel); hardware in the Browser until the
      unified hardware device; Audio Units; a real many-channel capture for the README mixer screenshot.
    - Found but not yet decided or scheduled: plain-language Audio Settings (render-ahead hint, buffer in ms) and an
      output channel-pair picker; editable plugin folders; File ▸ Open Recent; all panel toggles under View; clearer
      status-bar wording ("MIDI outs: 1", timing statistics in a tooltip); limiting which tracks **Use for all tracks**
      rewrites (it also changes plugin tracks), or confirming first; test plugins labeled as tests and removed from
      Suggested; missing devices shown by name with a badge instead of brackets; a rebindable computer-keyboard toggle;
      and a notice when a MIDI port disappears. The adaptive top-bar transport (issue #148, item 18) removed the BARS
      label over elapsed time and the empty loop well's "– + –" (an empty loop range now reads "–"), and replaced the
      octagon Panic glyph with a warning triangle that is muted at rest and red only on hover or when fired; whether
      that settles the "neutral Panic glyph" request is the owner's call.
18. **Minimal chrome and Pip Foot junction (branch `team/minimal-ui-2-chrome`, ADRs 0036 and 0037 notes of
    2026-11-29), deferred or not built:**
    - **Pane switcher:** the designed quick switcher between panes was built on a stacked branch that was dropped; not
      in this branch.
    - **Browser filter:** the redesigned Browser filter was also on a dropped stacked branch; the Browser keeps its
      existing search and category filters.
    - **Detached, full-screen Device View** with the chain stacked in rows and re-laid out (snapped) on resize: a
      council idea, not designed or built.
    - **Adaptive top-bar transport ([issue #148](https://github.com/djflan/Bluestone/issues/148), branch
      `team/adaptive-top-transport-resume`):** built. The user selected the Right option and round 5 concept 03 ("All
      lamps") with adaptive stress-test card 03 sizing. The transport is one row in the top bar: a continuous recessed
      frame with go to start, Play/Stop, and Record; back and forward one bar; the adaptive counter with beat lamps;
      stacked left-aligned tempo/meter in one edit target (a labeled flyout); the loop lamp with its range; the
      metronome, Pre, and computer-keyboard lamps; the amber MIDI input lamp (`Transport.MidiLamp`); and, past a
      hairline, a warning-triangle Panic lamp that flashes red when fired. All transport editors follow their anchors
      on resize and preserve commit/cancel and focus return. Enabled count-in is a cyan lamp that turns red only while
      counting in, and counter/tempo digits use regular weight, as in the reference.
      At the user's request the build departs from the reference: every transport control is an unframed lamp (no
      frame, fill, or outline idle or lit; the glyph lights and throws `Theme/LedLight` light, hover and press give a
      soft fill, focus keeps its ring); go to start sits next to Play, and the locate lamps hold their light briefly
      after a click (`Motion.ActionFlash`); loop, count-in (1 to 16 bars), and keyboard settings open from right-click
      (or Shift+F10 or menu key) popovers on their lamps, with no secondary buttons, and the keyboard lamp shows no
      octave; the loop-range readout ("5-9", or "–") is sized to its text rather than a fixed slot; beat lamps fade
      smoothly per Settings ▸ Display ▸ **Beat lamps** (Trail, the default, or Flash); and the project name is no
      longer repeated in the top bar. Approved counter widths are unchanged. Below the 1040-DIP minimum window width,
      the Inspector then Browser collapse to keep the arranger usable and can be reopened from the status bar or View menu.
      Earlier validation, recorded at `7242e5e` (before the unframed lamps, popovers, and beat-lamp setting) and not
      re-run for these notes: Release solution
      build (zero warnings/errors), formatting, unit 2225 passed/7 skipped, integration 197 passed/13 skipped, and UI
      472 passed/6 skipped; native Release captures at exact 1040/1440 DIP of stopped, playing, count-in, recording,
      and keyboard off/on, reviewed beside the approved reference; and rendered coverage with measured font-size floors
      for all 14 stress rows. Final user approval was given in chat after the revised beat-lamp preview; PR readiness
      is complete.
      Deferred or not built:
      - The **Trail** length is fixed at three beats (`MainViewModel.TransportBeatTrailBeats`) and is not user-settable.
      - A long loop range widens the transport, since the readout is sized to its text and does not shrink; the
        width changes only when the loop is edited.
      - The count-in length (1 to 16 bars) is not saved between sessions; recording preferences as app-wide settings
        remain in item 17.
      - Unused tokens and styles from earlier layouts remain: `Width.TransportFixed`, `Width.TransportLoopRange`,
        `Height.TransportBar`, and the `RecessedWell.field`/`timeWell` transport well styles.
      - Support beyond 16 beat segments (a longer meter shows 16 lamps) and bar numbers of five or more digits,
        without clamping the musical model.
      - Screen-reader and cross-platform (macOS, Linux) rendering have not been verified. Physical MIDI, audio, and
        timing verification is outside this option and is not claimed.
    - **User-adjustable side-pane widths:** removed in favor of the fixed, equal `Width.SidePane` (240 DIP); saved
      `LeftExtent` and `RightExtent` values are still read and written but ignored.
19. **F7 brand identity and animated splash (branch `agents/bluestone-f7-identity-redesign`), deferred or not built:**
    - **Accepted as close as practical to the reference.** Remaining visible gaps: the cracks are sparser and less
      hazy than the reference's, the stone between them is smoother and darker, and some amber channels read as flat
      ribbons where their light spills over wide ledges.
    - **Asset propagation:** the README shows the F7 lockup (`docs/images/bluestone-logo-dark.png` and `-light.png`,
      rendered by `BrandRenderSheet.RenderTheReadmeLockup`). The unreferenced old `bluestone-mark.png` and
      `about-bluestone.png` were removed. Website and marketing assets, where they exist outside the repository, are
      not updated. The app's window, taskbar, and Dock icons draw the new mark at run time. ADR 0054 records the
      brand definition.
    - **Software renderer start-up:** without a GPU, the marble's one-time bake runs on the render thread and holds
      the first splash frame about 2.4 s at 2x (about 0.8 s later than `main`); afterwards frames are about 15×
      cheaper than `main`. Fix: bake at reduced resolution or on a worker thread on the raster path.
    - **Thin white perimeter** (`F7Perimeter.Thin`) is a comparison style only; it is not used anywhere.
    - **Not verified:** Windows (ANGLE) and Linux rendering of the shaders; non-Retina displays; re-bake when the
      splash moves between displays. The raw-color lint cannot see SkSL or `SKColor` literals, so keeping brand
      colors in `Brand/F7Art.cs` relies on review.
20. **Design-language follow-ups:** comparing ruler numerals in `Font.Ui` and `Font.Mono` remains deferred; they
    continue to use `Font.Ui`. This style-guide pass did not include a broader screen-reader audit.
21. **Plugin event output (ADR 0056, [#185](https://github.com/djflan/Bluestone/issues/185)), deferred or not built:**
    - Fan-out through one shared plugin MIDI-effect instance to several source routes: resolved in the engine by event
      wires (P2b-1, [#212](https://github.com/djflan/Bluestone/issues/212)); Bluestone's own process
      (`BLUESTONE_ENGINE=0`, frozen until P3c) still serves one source route per effect.
    - Sample offsets and heard-time scheduling for external MIDI outputs after a plugin event source: [#190](https://github.com/djflan/Bluestone/issues/190).
    - External MIDI outputs get no system exclusive from a source route: [#190](https://github.com/djflan/Bluestone/issues/190).
    - In Bluestone's own process, a depth-1 source does not fall back to depth 2 after repeated misses (each miss is a
      silent block); the engine's instance does: [#193](https://github.com/djflan/Bluestone/issues/193).
    - The one-block-delayed event edge (`AudioGraphRealizer.DelayEventsOneBlock`) was deleted in P2b-1
      ([#212](https://github.com/djflan/Bluestone/issues/212)); a future block-delay feature needs an ADR.
    - During a count-in, the negative song position given to run-time plugin stages on routes is not clamped: [#194](https://github.com/djflan/Bluestone/issues/194).
    - Engine-side tests are missing for source routes to external outputs, arrangement playback through a source route
      in the engine, and the engine route's per-block SysEx reset, song position for pumped stages, and source-node
      publication across threads (`Volatile` reads): [#194](https://github.com/djflan/Bluestone/issues/194).
    - Not verified: real third-party plugins with an event output; Windows and Linux (not run or measured there for
      this change);
      real device callbacks and heavy-DSP plugins (timing measured with reference plugins in worker processes, macOS).
22. **Single engine graph ([ADR 0057](adr/0057-single-engine-graph.md)), deferred or unverified:**
    - Implementation is tracked in [#208](https://github.com/djflan/Bluestone/issues/208); P0 changes no runtime code.
    - P2b-2 (#213) now measures both engine live-input paths and software-loopback model agreement on macOS.
      Remaining cutover evidence includes graph swap timing (#207), engine MIDI arrival/thru (#214), and measured
      callback counts and render tails (#219). Physical MIDI/audio loopback remains an M1 gate.
    - The in-process MIDI `edit` repetition was cut for the P0 probe budget; #214 owns the repeated
      `edit` loopback evidence and reconciliation of the dispatch and receipt counts before cutover.
    - Native Windows engine timing remains for #216/#217. No physical loopback was run in P0; Tier 2 Linux
      timing and hardware behavior remain unverified per G3. The
      [P0 baseline record](https://github.com/djflan/Bluestone/issues/209#issuecomment-7469949915)
      records the measured macOS paths, misses and probe limitations.
    - The owner accepts that a misbehaving plugin may leave a note sounding after a seek until Panic; routine
      seek handling trusts the plugin rather than retriggering held live notes.
    - Offline export cannot synthesize a physical instrument's return. The P2e export/capture boundary must be
      explicit; hardware return and capture behavior is tracked in [#177](https://github.com/djflan/Bluestone/issues/177).
    - **P2b-1 ([#212](https://github.com/djflan/Bluestone/issues/212), with #225), deferred or not built:**
      - A source → external output route (still a route until P2b-3, [#214](https://github.com/djflan/Bluestone/issues/214))
        is left out and reported. Before P2b-1 the nearer way claimed a plugin MIDI effect; now the graph always runs
        it for a source → instrument way. The P2b-2 graph ingress covers live input to plugin instruments; hardware
        output remains P2b-3. Reported means `LiveInput.RouteProblems`; no UI shows it yet.
      - A plugin whose release the engine abandoned (stalled worker or release `PluginError`) stays silent until its
        worker is restarted; recovery is not automatic, and notes it held may still sound inside it (#225 boundary).
      - Event-only built-in nodes keep their own tick clock from the block tempo; they do not follow song position or
        jumps (as the routes they replace did not).
      - A release carried by a block the consumer's worker withdraws is lost, for wires as for scheduled and live
        input: [#236](https://github.com/djflan/Bluestone/issues/236) (gates M1).
      - The serial probe misses blocks under in-process `app` load (GC suspension of the probe's managed driver thread):
        about 1.5 a minute on macOS, 27 in 60 s on Windows. Both have 0 with the load isolated and 0 under `none`.
        Engine paths are accepted isolated (ADR 0043). The serial probe with `--pressure app --isolate --child-pressure edit`
        had 0 steady-state misses and 0 lost wire events on both macOS and Windows (2 × 60 s and 3 × 300 s each at
        48 kHz, 128 frames; max GC pause 0.983 ms on macOS, 2.17 ms on Windows). This completes the M1 measurement in
        [#237](https://github.com/djflan/Bluestone/issues/237); it is probe evidence, not a physical device test.
      - Wire events into a consumer that does not render a block (gated by its lease turn or a release barrier) are
        dropped without being counted; a built-in event node drops output beyond 512 events a block, releases included.
      - Not verified: Linux (the probe and `--check-allocations` ran on macOS and Windows); third-party plugins with
        event outputs; real device callbacks
        (the serial probe paces blocks on a real-time thread with reference plugins in real worker processes).
    - **P2b-2 ([#213](https://github.com/djflan/Bluestone/issues/213)), deferred or not verified:**
      - Physical MIDI input and audio loopback, including unplug/reconnect and hardware-instrument behavior, remain
        for the consolidated M1 hardware session. The software evidence uses BlackHole 2ch on macOS at 48 kHz and
        128 frames; it does not establish physical-device behavior.
      - Windows engine live timing remains P3a (#216); Linux timing and hardware remain unverified per G3.
