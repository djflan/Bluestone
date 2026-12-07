# 0037. A device chain carries a parallel signal bundle

- Status: Accepted; amends 0022 and 0023; amended by [0056](0056-plugin-event-output.md) (a plugin with an event
  output replaces the chain's events; plugin instruments get a sidechain)
- Date: 2026-10-11

> **Accepted runtime mapping decision (2026-12-06; implementation phased):** [ADR 0057](0057-single-engine-graph.md) realizes the existing
> junction bundle as typed wires and connections/receivers/sidechains as taps. Engine note activity moves to
> observed wire events (P2d), not compiled note ranges or track-wide held keys. There is no project-format or
> UI change in the proposal.

## Context

ADR 0022 runs a chain's events device by device: each device gets the event classes its definition handles, and
everything else goes around it. An instrument (events in, no events out) **took** the classes it handled out of the
chain. A chain therefore behaved as "MIDI until the first instrument, audio after it": a second instrument after the
first never received notes, and a note effect after an instrument had nothing to transform.

Bluestone's device chains are inspired by the workflow of Bitwig Studio's: notes, non-note control and protocol
events, and audio travel through a chain side by side, with timing and transport as shared context. Each device works
on the signals it understands and passes the others on. The audio side already did this: `ProjectAudioGraph` puts an
instrument's output beside the audio already in the chain (so instruments layer), an audio effect replaces the audio
with its output, and a note effect leaves audio alone. Only the event side was exclusive.

## Decision

- A chain carries a **bundle**: expressive note events, other control and protocol events (controllers, programs,
  pressure, pitch bend, SysEx), and audio buses, against shared musical time and transport.
- Devices transform what they handle and **pass through** what they do not. This was already true for unhandled
  classes; it is now also true for the classes an **instrument** handles: the instrument plays them, and they continue
  down the chain. Two instruments in a row both play the same notes and their audio layers; a note effect after an
  instrument transforms the notes the instrument passed on; an audio effect between instruments passes notes on.
- `DeviceDefinition.EventThru` makes thru explicit for a definition that needs something else: `None` makes a
  specialized instrument end the note path; a set of classes makes a note effect mix its input with its output.
  `DeviceDefinition.PassesThrough` is the effective set: `EventThru` if given, otherwise the handled classes for an
  instrument and none for other devices, always limited to what the device handles.
- `ChainRunner` sends the passed-through classes around the device and merges them back in canonical order, exactly
  as for unhandled classes, with no new allocation once its buffers have grown. `SignalGraph` no longer reports
  notes that an instrument played and passed on as going nowhere; only classes no instrument handled are unheard.
- Routing validation follows the same rule. `SignalPresence.Through` (used by `SignalRoutingValidator` and when a
  track joins a group) removes after a device only the handled classes it does not pass through, read from the same
  `DeviceDefinition.PassesThrough`. An event connection from an instrument's device tap or from its track's output
  therefore carries the notes the instrument passes on; ADR 0023's "an event tap after an instrument that consumed
  everything carries nothing" now holds only for an instrument whose `EventThru` ends the note path.
- The internal note model stays independent of raw MIDI; MIDI 1.0, MPE, MIDI 2.0, and plugin formats remain
  boundary concerns (ADR 0018). Nothing here ties the bundle to stereo or to MIDI channel semantics.

- **Junctions.** A chain of n devices has n + 1 junctions, as in Bitwig's device panel: its input (before the first
  device), the output of each device, and the last one, which is the chain's output. Each carries the whole bundle.
  Every junction is a routing source (ADR 0023), and a device can declare input ports that bring signal from elsewhere
  into the chain at that device (receivers, sidechains). The **Note Receiver** and **Audio Receiver** are such
  devices: they take a source from anywhere (another track or rack, its input, or the point after any device, including
  an earlier point of their own chain) and mix it with the chain's signal or replace it; the Audio Receiver has a gain.
  Live input from a receiver's source is not brought in (only the track's own live notes pass or stop). Automation of
  an Audio Receiver's Gain or Replace is not yet applied to its audio during playback: the stored values are (the Note
  Receiver's Replace follows automation, as any built-in note effect's parameters do).
  (Renamed since: the Note and Audio Receivers are now the **Note Source** and **Audio Source**, with definition IDs
  `bluestone.routing.note-source` and `bluestone.routing.audio-source`; their input port reads "From". No migration
  of the earlier IDs is kept.)
  A plugin audio effect's `sidechain` input feeds its first auxiliary input bus (ADR 0033): connected audio is summed
  apart from the chain's, aligned by delay compensation, and ignored by a plugin that has no such bus. Each junction's audio can be metered (ADR 0032): a chain's
  input by the chain's ID, the rest by the device before it, measured only while a view watches it
  (`IAudioPlayback.WatchJunctions`), so a project's many junctions cost nothing until shown. A meter point sums its
  sources as they are, without delay compensation, so it never changes what is heard; sources with different latencies
  at one junction can read lower there than where compensation aligns them. Each junction also has a
  **note lamp**, lit while notes are held there: during playback from the compiled signal graph
  (`SignalGraphResult.NoteActivity`, the held tick ranges at every junction, read at the playhead, so nothing is added
  to the real-time path), and for live input while keys are held on the chain's track (`LiveInput.HasHeldNotes`) at
  every junction notes can reach. The live lamp is therefore approximate: it does not follow what a device does to live
  notes (an arpeggiator's steps, a filter that blocks them), is not shown for racks, and counts a key by channel and
  pitch, so two inputs holding the same note on one track share it. The playback lamp reads each note's held range, so
  after starting or seeking into the middle of a note (which playback does not restart) its lamp is lit until that note
  ends. The Device View keeps the
  indicators in `JunctionSignal`s, which the UI draws as Bitwig-style indicators between devices, not as meters.

**Update:** The default junction level style is now peak alone, for a quick signal check. The original average-and-held-peak
style remains available, and previously saved choices are preserved.

The Device View draws each junction as a **seam** in the gap between panels (`JunctionSeam`): the hairline the chain
reads along; a slim stereo level of thin LED segments (sky blue through indigo and magenta to red at full scale,
`Meter.*` tokens) that originally defaulted to the average level with the peak held as one segment, or the peak alone; and
under it a small MIDI connector icon that glows (`Junction.LampColor`, derived from `Meter.Low`) while notes are held,
fading over `Motion.LampRelease`. Only what can be at a junction is drawn, and an idle seam is quiet. Settings ▸ Display
chooses, for every view, where the indicators sit (top, upper half, lower half, bottom) and what the levels show; the
choice is an application preference (`display-settings.json`), not part of the project. A seam is also where a
junction is used: hovering shows a **+** that aims the Browser's next insert at that gap (marked like a drop's
insertion marker, and named in the Browser's target line); its context menu offers *Insert Device Here* and *Route from
Here…*; and a junction a connection takes signal from shows a small tap on the wire that opens the connections from
there. A receiver's panel shows its source as a pill (the source track's colour and point, "Pad · Output") and a
*Mix | Replace* switch; an effect plugin whose worker reports a sidechain bus, or whose sidechain is connected, shows
an **SC** chip in its header, outlined until something keys it. Both open one `SourcePickerViewModel`: every track and
rack with its input, each device's output, and its output, filtered by typing, offering only points the routing
validator accepts for that input. Choosing replaces the input's source as one undo step.

The UI shows this model rather than hiding another: Device View panels are coloured by role (note, instrument, audio,
other), the chain runs between fixed input and output nodes, and nothing in the chain suggests a MIDI-to-audio
conversion point.

## Consequences

- Chains that put an instrument before note effects now send notes on to those effects; previously they received
  nothing. There is one user and no compatibility requirement, so existing projects simply change behaviour.
- `ChainRunnerTests` and `SignalGraphTests` cover pass-through, layering, note effects after instruments, explicit
  thru, and the diagnostic change; `SignalRoutingValidatorTests` cover routing from after an instrument, with the
  default thru and with `EventThru = None`.
- **Live input fans out like playback.** `LiveRoutePlan.FindAll` follows the whole chain (every plugin instrument plays,
  note effects after an instrument get the notes it passes on, an instrument whose `EventThru` ends the note path
  stops it) and every event connection, from the chain's output or any point inside it, to every usable external port,
  each target with the stages in front of it; a plugin instrument is played once. `LiveInput` keeps one runner per
  target, and the engine plays thru on every route of the track. Every plugin instrument the monitored track plays is
  monitored and live-played (ADR 0043 decision 6). Each target runs its own copy of the stages before it, so an
  arpeggiator in front of two instruments runs twice, in step. A plugin MIDI effect is one running instance, so only
  the first route through it is played live; later routes that would share it are left out of live input (playback
  still plays them). A track or rack reached along two routes is followed along the first only, so a second route with
  different stages in front of it (a dry and a transposed path into one rack) is not played live. When a track's live routes
  change while notes are held, the old route is released before the new one starts, and its plugin note effects stay
  loaded for 250 ms so the releases reach them; a stateful effect shared by both generations can, rarely, see the new
  route's first block before the old route's last release.
- Plugins that put out MIDI are still not routed on (ADR 0033); a future note-producing instrument would add its
  output to the bundle as a note effect does.
- Per-note expression, audio-rate modulation, and multichannel (beyond mono and stereo) buses are not implemented,
  and the domain's note events do not yet carry a stable per-note ID. Nothing in the bundle prevents adding them:
  pass-through is decided by event class, not by MIDI channel and key, and channel counts are not part of the device
  contracts this ADR touches.

## Amendment: Identity R6 junctions

The seam is now a `ChainJunction`: a MIDI port glyph at the top, lit while notes are held, and a stereo LED ladder
with a clip lamp that shows the average with the peak held above it (the then-default) or the peak alone. The Out card
shows the chain's output on a wider meter. Insertion, routing taps, and the context menu are unchanged. Settings ▸
Display no longer chooses an indicator size, LED shape, or position; it keeps the level style and adds a signal
gradient (split into independent families by the amendment below). Meter colors come from user gradients, not the `Meter.*` tokens; the clip
lamp is a fixed red outside the gradient.

## Amendment: separate indicator colors and LED motion

Junction and Out meters use `DisplaySettings.ChainGradient` through `MeterGradient.Chain`, independently of the
mixer meters and gain LEDs. The junction's MIDI light (the port glyph then; the round MIDI LED since the 2026-11-29 note below) uses one saved `MidiColour` (default `#3CCBF4`), not a
gradient. Clip lamps remain fixed red. Settings ▸ Display edits these application-local preferences. ADR 0053 supersedes the earlier migration behavior: old
gradient, MIDI-color, and peak-marker keys in `display-settings.json` are ignored rather than migrated; the active
theme supplies their defaults.

Meter cells warm up over about 20 ms and fade to dark over 90 ms; held-peak cells fade over 90 ms without warm-up.
Clip and MIDI lamps fade over 140 ms and light immediately. This display-only motion does not change metering,
note activity, or the clip latch. `LedFade` and `LedWarmup` default on and can be disabled independently; the
system reduced-motion preference overrides both on macOS and Windows. Linux currently uses only the application
switches because its system preference is not detected; cross-desktop support is tracked in
[issue #156](https://github.com/djflan/Bluestone/issues/156).
The UI-thread `LedMotion` clock requests frames per window only while LEDs are changing and stops once they
settle. The allocation evidence and its limits are recorded in ADR 0043; this is not a hardware timing claim.

## Note (2026-11-29): "Pip Foot" junction layout

The junction's MIDI port glyph at the top of the seam and its "MIDI" caption are removed. A single round MIDI LED
(a 7 DIP lens in an 8 DIP socket) now sits centred in the seam's foot, where the flow chevron was, level with the
cards' footer row (20 DIP foot). The LED is always drawn: hovered, or focused from the keyboard, the insertion + (a
24 × 24 target) appears as an opaque disc over the lower end of the ladder well, above the LED, without moving
anything; a click's focus does not hold it. On the bare last gap the + sits on the same foot row. The stereo ladder's
well starts about 2 DIP under the cards' header divider and narrows to 10 DIP (a 1.5 rim around two 3 DIP columns a
pixel apart), and the seam (`DevicePanel.Gap`) is 18 DIP (it was 34 before the minimal-UI work). The routed tap stays, centred on the cards'
header midline above the well. Nothing else changes: the MIDI LED keeps the saved `MidiColour`, the LED glow and
strength (its bloom falls off inside the seam's half-width and is clipped to the seam, so it never lies over a card),
the 140 ms lamp release, and the reduced-motion override; idle it is the well with a trace of the MIDI colour, and
where notes cannot pass its socket holds an empty lens inside a muted ring. The ladder keeps warm-up, fade, peak hold,
the latched clip lamp (Delete clears it), and the level style. Tooltips and screen-reader text now say "MIDI notes
held" or "no MIDI notes", since no caption names the light. `ChainJunction.Caption` and `ShowCaptions` remain, but no
product view sets a caption, so the Device View currently shows none.
