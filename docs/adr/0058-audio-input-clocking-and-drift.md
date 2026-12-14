# 0058. Audio input clocking and drift

- Status: Accepted; amends 0032 ("One clock", "Device loss") and 0044 (audio in the engine); refines the
  "Audio-input clocking is decided first" bullet of 0057's amendment (2026-12-13)
- Date: 2026-12-13

## Context

Slice 2 ([#172](https://github.com/djflan/Bluestone/issues/172)) adds audio input as a graph node kind
(0057, G4) after M1. Its first decision gate is decided now, as design only. That way P2b-3
([#214](https://github.com/djflan/Bluestone/issues/214)) designs the block driver and the no-audio clock once
([#231](https://github.com/djflan/Bluestone/issues/231)). This record makes no code or ABI change.

- **Today.** The native layer (ABI 4) opens output and input as separate cpal streams. Each input callback
  calls into .NET with `CaptureInfo { frame_position, input_latency_ns, callback_index, sample_rate }`.
  `AudioInput.cs` re-stamps the block with `Stopwatch` at managed entry, minus that latency. ADR 0043's audio
  loopback uses that input stream. cpal 0.18.2 has no duplex stream API.
- **Block driving.** The block follows the output callback (0049). The transport follows the output device's
  clock through `TakeDrift`/`Nudge` (0032 "One clock"; 0044 step 6). 0057 makes the device callback and a
  no-audio timer mutually exclusive drivers of one block executor, says no-audio mode "makes no promise to
  synthesize an audio input", and forbids inferring capture time from an output deadline.
- **Device loss.** `AudioHost` replaces a lost output with the system default, or waits (0032 "Device loss").
  With capture running, that would silently pair the input with a different clock.
- **Hardware.** The owner's interfaces (RME Fireface UFX III, Focusrite Scarlett 18i8) are each full duplex on
  one clock. Tier 1 is Windows and macOS. Linux is Tier 2 and unverified (`docs/platform-support.md`).
- **Council inputs (Kenji, Milo, Jules, Theo, 2026-12-13).** On WASAPI, the offset between capture and render
  streams changes on every open. cpal's WASAPI capture does not request `AUTOCONVERTPCM`. Both findings come
  from code reading and are to be confirmed in Slice 2.
- **Bitwig parity.** Bitwig Studio uses one selected device for input and output, and on macOS and Linux can
  create a Combined Audio Device from several interfaces with a chosen clock master (Bitwig user guide, "Audio
  Settings, and Combined Audio Devices"). The owner chose separate streams, a built-in combined device on
  macOS, and the Automatic rate for input on WASAPI (2026-12-13, [#231](https://github.com/djflan/Bluestone/issues/231)).

## Decision

**Streams.** Audio input uses a separate input stream on the existing cpal input path. There is no native
duplex stream in 1.0.

**Block owner.**
- The output device's clock owns the block whenever an output is open: the direct callback, or the
  render-ahead thread paced by the output ring. Otherwise the no-audio timer does (0057).
- Input never drives or paces the block in 1.0.
- With no output open, capture is unavailable: input nodes are silent and report a problem.
- There are exactly two concrete drivers. Each block gets a context that does not depend on its clock source:
  driver epoch (generation), processing-cursor frame, monotonic presentation time of frame 0, rate, frame
  count, and a discontinuity flag. No third-driver abstraction is built. An input-clocked driver would need a
  new ADR.

**One clock domain for 1.0.**
- Input and output share one clock domain in one of these ways:
  - the same physical interface: the same Core Audio device, or the same ASIO driver (0046);
  - on WASAPI, input and output endpoints whose container ID matches (the friendly name is only a hint);
  - on ALSA, the same card (Tier 2, unverified);
  - an aggregate device the OS presents as one device, such as a macOS Aggregate Device, whose drift
    correction is the OS's job.
- **Admission.** A pairing is refused at selection, before arming, only when identity *clearly* shows
  different devices. Devices that report the same clock domain where the platform exposes it (Core Audio
  `kAudioDevicePropertyClockDomain`, nonzero and equal; to be confirmed in Slice 2) are not "clearly
  different". On macOS the reason offers a Bluestone combined device. When identity shows the same
  device or clock domain, or is ambiguous, the pairing is admitted.
- **Rate.** The engine runs at the device's rate (0049 Automatic); there is no fixed-ratio sample-rate
  conversion in the engine in 1.0. The input must open at the engine rate or it is refused with a reason. On
  WASAPI shared mode, where a fixed rate other than the mixer's is converted by Windows for output only (0049),
  audio input requires the Automatic rate or the mixer's rate; otherwise input is refused with a reason that
  says to choose Automatic.
- **No resampling** in Bluestone in 1.0, and no software aggregation of independent clocks. Cross-clock support
  through Bluestone's own resampler remains a direction, not a commitment.
- **Combined devices on macOS (Bitwig parity).** Bluestone creates and manages a combined device itself:
  a private Core Audio aggregate device (`AudioHardwareCreateAggregateDevice`) built from interfaces the user
  checks, with one chosen clock master and the OS's drift correction on the others. Bluestone persists the
  member device UIDs and the clock master, recreates the aggregate at launch, and opens it as one device in
  the same way as any other interface. Drift correction is the OS's job, so the rules above do not change.
  This is a separate item in Slice 2, owned by `Audio`. User-built Aggregate Devices remain supported. Linux
  (Bitwig offers combined devices there too) needs Bluestone's own resampling and is deferred (Tier 2).
  Windows has no OS aggregate and gets no combined device in 1.0.

**Runtime drift guard (mandatory).**
- Measure input frames against output frames over host time, and measure the capture ring's fill.
- If either leaves a bounded band, slip at a block boundary: drop or repeat frames, mark a discontinuity,
  count it, and report a problem in words. Never stretch audio.
- `TakeDrift`/`Nudge` remains the only transport-drift correction. The input measurement never nudges the
  transport.

**Input alignment.**
- A block reads input through a fixed delay *K*, prepared once per epoch. *K* is derived at priming from each
  stream's own timestamps, because the inter-stream offset changes on every open. The block does not read
  whatever happens to be in the ring.
- Reading inputs is a bounded step before graph processing that never blocks. Missing input is silence plus
  a counted discontinuity. The block never waits on capture.
- *K* and the ring latency appear in the latency display ([#172](https://github.com/djflan/Bluestone/issues/172)).
- Monitoring requires the engine's live render-ahead queue at 0 (0044). In buffered mode the queue adds to
  monitored latency.

**Device loss.**
- **Input lost:** input nodes go silent with a discontinuity, and the saved binding stays. The input is
  reopened when the same Core Audio DeviceUID or endpoint ID reappears in off-thread enumeration polling (cpal
  has no arrival events), and only when the match is unambiguous. Bluestone never silently falls back to the
  default input.
- **Output lost, or playing on a fallback output:** capture pauses and never pairs with a fallback output's
  clock. If no output opens, the timer takes over through a fenced handoff:
  - the takeover is bounded and never blocks: a watchdog counted in buffer periods, then a compare-and-swap
    on an owner word that carries the generation (the watchdog value is measured, not asserted);
  - presentation time never runs backwards: the new anchor is at or after the end of the last presented
    block, including device latency and the render-ahead queue;
  - the processing cursor is frame-exact: no frame is processed or sent twice.
- **Any reopen** (device, rate, block size, or `StreamInvalidated`) reopens both streams and starts a new epoch.

**Capture timestamps.**
- The source is the backend's device capture instant: WASAPI `GetBuffer`'s QPC time, Core Audio's
  `mHostTime`, ALSA's monotonic time.
- In Slice 2, ABI 5 carries it as an absolute host-clock value, with the frame position and a discontinuity
  flag. `CaptureInfo` gains `struct_size`. This replaces the `Stopwatch` re-stamp in `AudioInput.cs`.
- **Placement** uses a linear fit, per stream, of frame position against host time. Within one clock domain,
  placement is the frame domain plus a constant loopback calibration (0043). A discontinuity starts a new
  segment.
- Placement never uses the output deadline, the block's presentation time, or the monitoring mode.
- A per-device recording offset is reserved for the recording slice.
- Whether cpal's macOS `StreamInstant` uses the same base as .NET `Stopwatch` is unverified. Slice 2 tests it
  before claiming it. The private-aggregate behavior (creation, persistence across launches, drift correction
  per member, cpal enumerating it as one device) is also unverified until Slice 2.

**Ownership** (0057 "Compiler and identity").
- `Audio` (the Rust device layer and `Bluestone.Audio`): streams, the capture ring (single writer: the input
  callback; single reader: the block executor), drift measurement, capture timestamps and the per-stream fit,
  and device identity data in the device list.
- `Engine`: driver selection, epochs, preparing *K*, slip policy, takeover, and problem reports.
- `Application`: admission when an input is selected (the engine checks again at open), and recording
  placement through the transport mapping, as `MidiRecorder` does for MIDI.
- Whether the ring is written natively, so a .NET collection cannot overrun the device's capture buffer
  (0032's measurement), is Slice 2's choice under 0026.

## Considered options

- **A. Native duplex stream.** Rejected for 1.0. cpal 0.18.2 has none. Bypassing cpal per host costs 3–5
  weeks, and WASAPI would still need two clients, so it does not give one callback on a Tier 1 platform. 0026
  requires a measurement first. Revisit if owner-gear measurements show that *K* plus ring latency misses
  0043's input-to-heard target.
- **C. Separate streams with a drift-tracking resampler for cross-device input.** Not in 1.0. It adds
  real-time resampling with a continuously varying ratio, and quality and latency to prove on every Tier 1
  platform, with no 1.0 need. The M1 cross-device drift run is the evidence for revisiting it.
- **Fixed-ratio conversion (for example a 96 kHz device with a 48 kHz engine).** Not in 1.0. It would add
  conversion latency, filter cost and quality claims on both input and output. The engine follows the device
  rate instead.
- **Windows converts the capture stream too (`AUTOCONVERTPCM` on capture).** Not chosen. Requiring the
  Automatic rate keeps input on the device's own rate on every host, with no conversion in the capture path.
- **D. Defer to Slice 2.** Rejected. P2b-3's driver is permanent. Without these constraints it would be
  redesigned for capture, or grow a wait at the block boundary, which is a [#214](https://github.com/djflan/Bluestone/issues/214) stop condition. The owner
  decided to settle this now.

## Amendments to earlier records

- **0032 "One clock."** The output device's clock also clocks capture. Input never drives the block. The
  input-against-output measurement is separate from `TakeDrift` and never nudges the transport. Within one
  clock domain, input and output stay aligned by the frame domain. Across clock domains the slip guard above
  applies.
- **0032 "Device loss."** The fallback to the system default output still applies, but capture pauses while
  the output is on a stand-in device, and a lost input never falls back. Input loss and reconnection follow
  this record. The every-second check covers input streams too.
- **0044 (audio in the engine).** `AudioHost` opens and closes the input stream together with the output, and
  a reopen of either starts a new epoch.
- **0057 amendment.** This record is the separate ADR the "Audio-input clocking is decided first" bullet
  requires. P2b-3's block driver and no-audio clock follow its block-driver constraints.

## Consequences

- **Easier.**
  - P2b-3 builds two drivers and a context that does not depend on its clock source, with no capture work.
  - Slice 2 adds a ring and a node without changing who owns the block.
  - Recording placement is deterministic within one clock domain.
- **Harder.**
  - Two interfaces at once work on macOS only, through a combined device. Windows (ASIO off) has no OS
    aggregate, so it cannot do this in 1.0. Linux combined devices are deferred.
  - The private aggregate must be rebuilt at launch, and a missing member device makes it incomplete; treat
    that as device loss for the missing member.
  - A forced rate other than the Windows mixer's blocks audio input.
  - The ring adds about one input period plus margin compared with a duplex callback, and that latency is
    shown.
  - The drift guard takes seconds to detect small drift (50 ppm is about 2.4 frames per second at 48 kHz).
  - A slip during recording leaves a marked gap or duplicate.
- **Watch for.**
  - Container-ID gaps on WASAPI (ambiguous cases are admitted, and the guard catches drift).
  - A late callback after takeover (rejected by its generation).
  - Changes to *K* after a live/playback queue switch (a new epoch).
- **Verification.**
  - **Offline test backend** (`OfflineAudioDriver` plus scripted fake input) is the simulated proof of logic:
    alignment and *K*, a drift-guard trip, slips and discontinuities, a frame-exact handoff
    timer → device → timer, single dispatch, a takeover under forced interleaving, and generation ABA.
  - **Physical, at the M1 macOS session:** real-interface audio loopback; a long drift run on one device;
    cross-device drift (evidence for C); an Aggregate Device with and without drift correction; unplugging
    input and output separately; [#214](https://github.com/djflan/Bluestone/issues/214)'s handoff timing.
  - **Windows** at P3a/P3b.
  - **Linux** stays unverified (Tier 2).
