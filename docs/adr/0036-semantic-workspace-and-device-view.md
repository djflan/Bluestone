# 0036. A semantic workspace, Device Views as view instances, and local layout state

- Status: Accepted
- Date: 2026-10-11

## Context

Bluestone is becoming a device-oriented DAW, a workflow inspired by Bitwig Studio: a track's device chain is a
central place to work, not a list in an inspector. The device chain was edited in an inspector section
(`DeviceStripViewModel`): one instance, bound to the selected track, with an *Add a device…* combo box and up/down
buttons. Window layout was not saved at all, and colours, sizes, and margins were written inline across the views.

The owner asked for a device-centric slice: a dark design system, a workspace with regions, a dockable Browser, a
first-class Device View that can follow or be locked, several Device Views at once, and local persistence of all of
it, without a general docking framework.

## Decision

### Semantic regions, not free docking

The main window has fixed regions with strong default placement:

- **Global chrome**: transport and status (unchanged).
- **Primary**: the arranger.
- **Detail**: below the arranger, a tab strip of Device Views beside the existing piano roll, event list, MIDI
  monitor, and messages. Height is resized by its top edge.
- **Left and right side regions**: the inspector (left) and the Browser (right), one docked tool per side,
  resized by their inner edge.
- **Border rails**: thin strips at the far left and right holding an icon for each side tool and for any view
  that is not docked. A docked tool's icon is marked open; clicking it collapses the tool; clicking a collapsed
  icon docks it again, pushing and resizing the arranger. A tool stays open until it is collapsed or closed.

Each view (`WorkspaceView`) has a `Kind`, a home `Region`, and a `Placement`: **Docked**, **Collapsed** (an icon on
its region's rail), or **Detached** (its own window). Views share this one hosting model and are moved only between
their home region, the rail, and a window. There is no drag-to-dock, no splitting, and no tabbing a view into
another region. `WorkspaceViewModel` owns the views, the rails, the detail tabs, and the region sizes; the desktop
layer only reflects it (`MainWindow.AttachWorkspace`, `ViewWindow`).

No docking dependency was added. The regions are a handful of grid columns and rows, and the behaviour needed (one
tool per side, tabs in the detail region, detach to a window) is small and fully testable in the view model.

### Device View instances and model ownership

A Device View is a workspace view, not part of the track UI. `DeviceViewViewModel` holds only **presentation**:

- which chain it shows: unlocked (follows the selected track) or locked to a track or a rack by stable ID, or to
  the project's Master chain;
- which devices are collapsed, which is selected, and the horizontal scroll offset.

The chain, its devices, their parameters, bypass, and plugin state belong to the **project** and are changed only by
project commands. Each view builds lightweight panel view models from the project on every sync; device instances
are never duplicated because two views show them, so a bypass or parameter change in one view shows in the other,
while collapsing or selecting a device in one view leaves the other alone. Removing a locked view's track or rack
shows the view as unavailable rather than silently retargeting it.

Several Device Views may exist; the first is opened by default and **+** opens more. Each can be docked as a detail
tab, collapsed to the rail, or detached. A detached view gets a new control bound to the same view model.
Creating a rack locks the active Device View to it (**Back to the selected track** unlocks it). Opening a Master
insert locks a Device View to the Master chain the same way, before the Master is selected, so the view keeps the
chain although selecting the Master clears the track selection. A view locked to a track is never taken for it.

### The Browser is a palette; the Device View is the canvas

`BrowserViewModel` lists device definitions (built-in and scanned plugins), project racks, and hardware profiles, with
search and category filters. Recommendations are hints for the target chain (an instrument for a chain with none,
then effects); nothing is hidden or refused for being unusual. Insertion is by drag and drop onto a Device View,
which decides the chain and the exact gap (`DeviceViewViewModel.GapAt`, shown by an insertion marker). Double-click
or Return inserts into the **most recently active** Device View (`WorkspaceViewModel.InsertionTarget`), after its
selected device (or into the gap chosen with a junction's **+**, ADR 0037), if that view is open and shows a chain;
otherwise nothing is inserted and a message says why.
Bluestone never guesses a destination.

The arrangement is also an explicit drop target for Browser devices: empty space creates a named hybrid track with
the device and its default master audio path; an existing track's header or lane replaces that track's entire device
chain, leaving track content and track-level routing intact. A target preview distinguishes creation from replacement.
Both are one undo step. Device View gaps still insert and panel middles still replace just one device. Plugins are
started before committing a drop; a startup failure or a project/target-chain change during startup leaves the
current project untouched and reports why. A session generation, not the saved project ID, distinguishes document
loads and recovery; availability and the staged instance's running state are checked after startup and before commit.
Whole-chain replacement captures
outgoing plugins' live opaque state and parameters into `EditHistory.Execute`'s undo preparation. Preparation is
applied atomically with the replacement, without an extra undo step or an intermediate project notification; if the
edit is refused or changes nothing, neither preparation nor replacement is committed. Undo-only capture does not
update the host-value cache, so refusing the edit cannot cause a subsequent sync to reset surviving live settings.
It also holds the host lifecycle gate so audio-rate recreation cannot temporarily hide the outgoing instances, and
includes the last recoverable state of an outgoing instance that is already unavailable.
Replacement feedback is centered in the target track's visible portion, not the full height of expanded automation.

### Design tokens

`Theme/Tokens.axaml` defines the one dark theme as semantic tokens: surfaces, lines, text levels, states (hover,
pressed, selected, focus, warning, error, offline), signal accents (note, instrument, audio, other), typography,
spacing, radii, control heights, device-panel dimensions (fixed height; collapsed, small, medium, and large widths),
icon sizes, and motion timings. Views and styles use tokens, not raw values. `Palette` mirrors the colours that
custom-drawn controls need, and a UI test keeps the two in step. Small Bluestone controls (`Knob`, `ResizeHandle`)
are custom where the stock control would look generic; ordinary layout and text stay stock.

`Font.Ui` uses the packaged Avalonia Inter family, and `Font.Mono` uses bundled JetBrains Mono. Both use bundled
Noto Music as a fallback for musical symbols. All three include their SIL OFL 1.1 licenses in
`Bluestone.Desktop/Assets/Fonts`; fonts are fixed rather than user-selectable.

### Local layout state

View state is separate from the project and never marks it edited. `WorkspaceState` is a small versioned record,
serialized as JSON by `WorkspaceStore` in the user's settings folder:

- **User defaults** (`workspace-defaults.json`): the last layout, with project bindings removed (`AsDefaults`),
  used for a project opened here for the first time.
- **Per project** (`workspaces/<hash of the project path>.json`): the full state, including Device View locks
  (a Master lock is `lockedMaster`; older files without it load as before),
  collapsed devices, selection, and scroll offsets, all by stable ID.

Window bounds are stored per display configuration (`DisplayConfiguration.Signature`, the set of attached display
areas). On restore, `LayoutRecovery` uses the bounds saved for the current configuration, otherwise any saved bounds
still reachable on an attached display, fitted to it. A window is never placed off-screen. A detached view whose
display is missing is shown as a rail icon (`IsAwaitingDisplay`) but is still saved as detached with its original
bounds, so working on one display for a while does not destroy the multi-monitor layout; when the displays change and
its saved window lands on one again, it is detached again. Closing a detached window by itself docks its view; closing
the main window or quitting the app (which asks the main window's owned windows first) leaves views detached, so they
are saved, and reopened, as detached, and a quit cancelled at the unsaved-changes prompt changes nothing. Positions, sizes, and display areas are all kept in the
platform's desktop units (physical pixels on Windows and Linux, points on macOS), so they compare and fit in one
coordinate system; version 1 files, which kept sizes in device-independent pixels, are still read and converted when
applied. An unknown, unreadable, or malformed state file (a missing or null view, ID, bounds, or Browser state) is
ignored.

## Consequences

- The inspector no longer edits devices; its Devices section and `DeviceStripViewModel` were removed.
- New views join by adding a `WorkspaceViewKind` with a home region; they get docking, rails, detaching, and
  persistence from the same model.
- Region placement is deliberately restricted. A request to dock a view somewhere unusual is a new decision.
- Device panels are presentation over public definition data (parameter descriptors, categories, signal kinds), so a
  third-party device gets the same compact panel as a built-in one. Declarative third-party layouts, custom Avalonia
  editors, child-chain slots, and modulation can be added to the panel model without changing ownership.
- Detached windows depend on the platform honouring requested positions; recovery logic is tested, but behaviour
  with real monitors being attached and removed has not been verified by hand.

## Amendment: Identity R6 design system

This amends §Design tokens. R6 adds a shared custom control library: `SquareKey`, `TextKey`, `PowerGlyph`,
`RecessedWell`, `GutterPanel`, `DeviceCardPanel`, and the console controls (`ConsoleFader`, `ConsoleScale`,
`LedLadderMeter`, `GainLedGutter`, `PanKnob`), plus `Theme/Glow`'s exponential light falloff for custom-drawn glows.
They use the tokens like any other view. One exception to the token rule: meter colours are a user preference (the
signal gradient in Settings ▸ Display), applied at runtime through `Theme/MeterGradient` rather than read from
`Tokens.axaml`. The clip lamp stays a fixed token colour.

## Note (2026-11-29): minimal chrome

The minimal-UI work changes the desktop layer's reflection of this model, not the model:

- **No border rails.** The rails and their icons are gone. A hidden Inspector or Browser leaves no strip and comes
  back from its toggle at the left or right end of the status line, its shortcut (I, Shift+B), or, for the Inspector,
  View ▸ Inspector. The Mixer comes back from the top bar's **Mixer** toggle or Window ▸ Mixer. The **Collapse to
  Rail** actions on the Device View and Mixer menus are removed; a Device View is a detail tab, a detached window
  (**Detach to Window**, **Dock**), or closed. `WorkspaceViewModel` still keeps `LeftRail`, `RightRail`, the
  Collapsed placement, and `IsAwaitingDisplay`, but no view shows the rails.
- **Collapsed Device Views dock on restore.** Since there is no rail to show them, a Device View that an older layout
  saved as collapsed, or whose detached window's display is missing (`IsAwaitingDisplay`), is docked as a detail tab
  instead of shown as a rail icon. The awaiting view is still saved as detached with its bounds and is detached again
  when its display returns. Showing the Device View (E) brings a collapsed view back before a detached one. This
  supersedes the "rail icon" wording in Local layout state above.
- **Earlier wording.** The border rails in Semantic regions, "collapsed to the rail" in Device View instances, and
  "they get docking, rails, detaching" in Consequences describe the layout before this note; read them with it.
- **Fixed side regions.** The Inspector and Browser are docked at one fixed, equal width (`Width.SidePane`, 240 DIP)
  and run the full height down to the status line. Their inner-edge resize handles are removed; `LeftExtent` and
  `RightExtent` are still saved and loaded but no longer applied. The detail region still resizes by its top edge.
- **Historical transport placement (superseded 2026-11-30 below).** The minimal-UI decision placed the transport
  in the center-column footer, between the side regions, one row high (`Height.TransportBar`, 44 DIP), with a
  **More** flyout for controls that did not fit. This records the earlier decision, not the current placement.

## Supersession note (2026-11-30): consolidated adaptive top-bar transport

[Issue #148](https://github.com/djflan/Bluestone/issues/148) supersedes only the transport-placement and overflow
portion of the 2026-11-29 minimal-chrome note. The approved direction is a consolidated **top-bar** transport,
not a center-column footer. The remaining workspace regions, ownership, and local layout decisions stand.
The [saved transport handoff](https://github.com/djflan/Bluestone/issues/168) records the selected round 5 concept 03,
**"All lamps"**, with counter widths superseded by adaptive stress-test card 03. This is the selected design,
not a new design-selection round or evidence that the application has been validated.

- **One stable row.** Keep all controls present inside one consolidated top-bar unit, without wrapping, hiding
  controls, or a More overflow flyout. Preserve the surrounding top-bar identity, menus, workspace, and Settings
  behavior.
- **Lamp actions and modes.** Play becomes Stop in the same target during playback, recording, and count-in.
  Record glows red during count-in and recording. Permanent locate lamps provide go to start, back one bar, and
  forward one bar, preserving return-to-start. Loop, metronome, Pre/count-in, and computer keyboard are mode lamps;
  MIDI input activity is status-only, not a clickable mode. Count-in position and beat indication are red; during
  count-in the elapsed-time text is replaced by the count-in label at normal width; compact width retains the red
  position and beats without the label. The tooltip retains elapsed time.
- **Preserve interaction.** Keep the loop-range readout, loop editing, full keyboard settings and readout
  (octave, velocity, channel, and last note), existing shortcuts, editing commits, keyboard reachability,
  focus/return behavior, and accessible names and states. Interactive lamps remain semantic buttons or toggles,
  not decorative indicators with pointer-only handlers. At compact width elapsed time may move to a tooltip;
  during count-in the tooltip retains elapsed time. Tempo and meter are stacked in one edit target that opens
  labeled fields. Enter commits, Escape cancels, keyboard focus returns to the trigger, and open editors follow
  their anchors when resizing. Controls may not disappear.
- **Adaptive presentation through 16 beats.** The approved reference's counter-box widths (not whole-unit widths)
  are 170/110 px for 1–8 beats, 188/128 px for 9–12, and 188/150 px for 13–16, normal/compact respectively
  (1440/1040 window references). Beat segments share the available inner width. Width depends on meter and
  layout, not current beat, text length, playback state, or enabled modes. Extreme position, elapsed-time, and
  tempo text shrinks inside its box rather than clipping or moving controls. Production presentation
  uses current theme and `Font.*` tokens, not raw mockup CSS.
- **Unchanged implementation boundary.** Presentation derives observable meter/beat and control state from
  existing playback state; Desktop owns top-bar composition, lamp visuals, adaptive sizing, and text fitting.
  Reuse existing transport, seek, and edit commands. This changes presentation only: no domain musical-time
  change, engine scheduling/timing change, project-format migration, or engine/plugin protocol change.
- **Deferred limits and approval.** Presentation support beyond 16 beats and text beyond four-digit bars is
  deferred; these are not restrictions on the musical model and must not clamp or corrupt project values.
  Four-digit bars remain in the intended validation scope. Windows running-app validation at 1040/1440 DIP is
  complete; the user approved the running app. Approval of the mockup is not a hardware or timing verification,
  which is not claimed by this note.
- **As built, departing from the reference at the user's request.** Every transport control is an unframed lamp
  (the glyph lights and throws LED light; no frame, fill, or outline), not the reference's framed keys. Go to start
  sits just left of Play. Loop, count-in, and computer-keyboard settings open from a right-click (or Shift+F10 or
  menu key) popover on each lamp instead of secondary buttons; the count-in popover offers 1 to 16 bars. The
  keyboard lamp no longer shows the octave; the octave is in its popover. The loop-range readout shows the first
  and last bar and is sized to its text, so a long range widens the unit rather than shrinking; it changes only when
  the loop is edited. The MIDI input lamp is amber (`Transport.MidiLamp`), and Panic moved into the unit as a
  warning-triangle lamp. Beat lamps fade smoothly, following Settings ▸ Display ▸ **Beat lamps** (Trail or Flash), an
  application-wide display setting, not project data. The project's name is no longer repeated in the top bar; the
  window title carries it.
