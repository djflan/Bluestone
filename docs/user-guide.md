# Using the Bluestone alpha

This guide describes the application as it works today. Bluestone is alpha software; see the [README](../README.md) for current limitations, the [platform support policy](platform-support.md) for platform commitments, and the [roadmap](roadmap.md) for planned work.

## Start Bluestone

Released builds, when available, are on the [Releases](https://github.com/djflan/Bluestone/releases) page. They are self-contained and unsigned. On macOS, clear download quarantine once with `xattr -dr com.apple.quarantine <unpacked folder>`; on Windows, choose **More info** and **Run anyway** when SmartScreen warns.

To run from source:

```sh
dotnet run --project src/dotnet/Bluestone.Desktop
```

On macOS, MIDI playback, MIDI input and thru, and audio run in a separate Bluestone engine process so that editing cannot delay them. On Windows and Linux they run inside the application unless you set `BLUESTONE_ENGINE=1`; `BLUESTONE_ENGINE=0` keeps them inside the application on macOS too. This setting controls the engine process, not the platform support tier; see the [platform support policy](platform-support.md).

Without hardware, route tracks to **Bluestone Monitor** and open the MIDI monitor, or route them to **Bluestone Out** on macOS and Linux and select that virtual port in a software instrument. Drag a `.mid` file or a `.bluestone` project onto the window to open it.

## The window

The top bar holds the Mixer and editor toggles, undo and redo, the transport in the middle, and Settings at the right.
The project's name is in the window title, not the top bar. The status line's left and right ends show or hide the
Inspector and Browser. The transport stays in one row with no **More** flyout or controls that disappear at narrower
widths. From left to right it holds go to start, Play/Stop in the same button, and Record; back and forward one bar;
the position and elapsed time, with a beat lamp for each beat of the bar under them; tempo over the time signature;
the loop lamp and its range; the metronome, **Pre** (count-in), and computer-keyboard lamps; the MIDI input lamp; and
Panic.

Every transport control is a lamp: its symbol lights, with no frame around it. A mode lamp stays lit while its mode
is on. Go to start and back and forward one bar light briefly when pressed. Record glows red during count-in and
recording, and the position, beat lamps, and **Pre** turn red during count-in. The MIDI input lamp is status only: it
lights amber when MIDI arrives, and screen readers name it "MIDI input activity." Panic is a warning triangle that
turns red under the pointer and glows red for a moment each time it fires, from the button or Ctrl/Cmd + . (period).

Tempo is stacked above the time signature: click that readout, or focus it and press Enter, to edit either value.
Enter commits and Escape cancels the current field, then returns focus to the readout. The loop range shows the
loop's start and end bar positions (for example 5-9), or "–" when none is set. Right-click the loop, **Pre**, or
computer-keyboard lamp (or focus it and press Shift+F10 or the menu key) for its settings: the loop's start and
length, with the same Enter/Escape behavior; the number of count-in bars, 1 to 16, selected with arrow keys and
confirmed with Enter or Space, and **Count to downbeat** to count bars down instead of up; or the keyboard's octave and
velocity, with its channel and last note. The keyboard lamp itself doesn't show the octave.

When the window is narrower than 1280 DIP, the transport uses its compact layout: elapsed time moves into the
counter's tooltip and the other controls remain present. During count-in, the elapsed time is replaced by a count-in
label in the normal layout; the compact layout shows only the red position and beat lamps. The tooltip always
carries the elapsed time. If the window becomes narrower than its 1040-DIP minimum, the Inspector and then Browser
collapse to keep the arranger usable; reopen either from the status bar or **View**. The Inspector and Browser have a
fixed, equal width and run down to the status line. Each track header has square **M**, **S**, and record-arm keys.

Open **Settings** from the toolbar, the menu, or Ctrl/Cmd + ,. **Window ▸ Audio Settings…** and **Window ▸ Plugins…** open their pages directly.

Settings opens in a popover on the right, over the workspace, growing to the window's height so most pages fit without scrolling, which stays visible ([ADR 0051](adr/0051-settings-popover.md)). **Done**, Escape, clicking outside it, or tabbing out of it closes it; Escape closes an open list or color picker first. Shortcuts that edit the project, such as Ctrl/Cmd + T, close Settings before they act; single-key shortcuts such as I do nothing while Settings is open. Opening or closing Settings alone doesn't change your project or workspace, but a value you're still typing (such as the tempo or a name) is committed when Settings opens, just as when you click elsewhere.

## Reading the lights

Bluestone's lights always mean something is actually happening, so a glance tells you the state of the session:

- **Meters and junctions** light cell by cell with the signal passing through them; the red lamp above a meter means it clipped (in the Mixer, click the meter to clear it).
- **MIDI lights** show notes: the transport's MIDI input lamp flashes amber when MIDI arrives from a device, and a chain's junctions stay lit while notes are held.
- **Beat lamps** under the transport's position follow the count, one per beat of the bar (up to 16); see **Beat lamps** under [Display settings](#display-settings) for Trail and Flash.
- **Lit keys** are latched: **M** (mute), **S** (solo), and record-arm light their whole face while on; the transport's Play, Record, Loop, and other toggles light their symbol.
- **The selected device** in Device View is lit from the top; the others stay calm.
- **Aqua** marks what you've selected, where the keyboard focus is, and transport toggles that are on (Record, count-in, and Panic light red; MIDI input lights amber).

Nothing glows for decoration, and color is never the only sign: keys carry letters or glyphs, and problems are written out in words. **Settings ▸ Display** sets how strongly lights glow (or turns glow off) and whether they fade.

## Essential shortcuts

| Action | Shortcut |
| ------ | -------- |
| Play / stop | Space |
| Record or punch / metronome | R / K |
| Return to start / go to end | Home / End |
| Previous / next bar | , / . |
| Loop on / off | L, or double-click the loop |
| Loop selected clips or notes | Ctrl/Cmd + L |
| Nudge the selected loop by the grid / a bar | ← → / Shift + ← → |
| Panic | Ctrl/Cmd + . |
| Select tracks | Click; Shift-click for a range; Ctrl/Cmd-click to toggle; ↑ / ↓, with Shift to extend |
| Rename / mute / solo / delete selected tracks | Return / M / S / Delete |
| Add / duplicate / group tracks | Ctrl/Cmd + T / Ctrl/Cmd + D / Ctrl/Cmd + G |
| Undo / redo | Ctrl/Cmd + Z / Ctrl/Cmd + Shift + Z |
| New / open / save / save as | Ctrl/Cmd + N / O / S / Shift + S |
| Import / export MIDI | Ctrl/Cmd + I / E |
| Zoom and scroll time | Drag in the beat ruler; Ctrl/Cmd + scroll; pinch; Ctrl/Cmd + = / − |
| Move the playhead | Click the beat ruler; it snaps to the grid while the magnet in the arranger header is on (the default). Ctrl/Cmd + click ignores the grid |
| Zoom to project / selection / loop | Ctrl/Cmd + 0 / Shift + Ctrl/Cmd + 0 / Alt + Ctrl/Cmd + 0 |
| Inspector / Browser / Device View / piano roll / event list | I / Shift + B / E / P / D |
| Open / close Settings | Ctrl/Cmd + , / Escape (when no picker is open) |
| Computer keyboard input | Caps Lock, or the keyboard lamp |
| Shortcut reference | Ctrl/Cmd + / |

## Arrange and edit notes

Double-click a note clip or press P to open it in the piano roll. The piano roll edits one clip at a time and darkens time outside that clip.

### Arrangement

| Action | How |
| ------ | --- |
| Select clips | Click; Shift-click to add; Ctrl/Cmd-click to toggle |
| Move / copy | Drag; Alt/Option-drag copies; clips can move to another compatible track |
| Trim or extend | Drag a clip's left or right edge; trimmed notes are retained |
| Loop a clip | Drag the lower half of its right edge; drag the dashed line to change loop length |
| Create a clip | Double-click empty space, or add notes in the piano roll on a track without clips |
| Rename | Double-click the name strip, or select and press Return |
| Split / duplicate / delete | B / Ctrl/Cmd + D / Delete while the arrangement is focused |
| Automation lanes | Use + on a track; the arrow shows or hides its lanes |
| Automation points | Click to add, drag to move, Alt/Option-click to delete, double-click for hold/ramp |

Draw, move, or resize the arranger loop in the ruler's top strip. Ctrl/Cmd temporarily ignores the grid. Disabling looping keeps its range for later.

### Piano roll

| Action | How |
| ------ | --- |
| Arrow / pencil / eraser | 1 / 2 / 3 |
| Select | Click, Shift-click, marquee, or Ctrl/Cmd + A; Escape deselects |
| Add | Double-click, or drag with the pencil to set length |
| Move / copy / resize | Drag; Alt/Option-drag copies; drag an edge to resize; Ctrl/Cmd ignores the grid |
| Nudge / transpose | ← → by grid; ↑ ↓ by semitone; Shift increases the step |
| Velocity | Drag velocity stems, draw a ramp, or use Alt/Option + ↑ / ↓ |
| Controllers | Choose a lane and draw with the pencil or erase with the eraser |
| Quantize | Q; Shift + Q includes note ends |
| Copy / cut / paste / duplicate / delete | Ctrl/Cmd + C / X / V / D; Delete |
| Zoom time / key height | Ctrl/Cmd + scroll or drag in the ruler / Alt/Option + scroll |
| Exact values | Use the position, length, pitch, velocity, and channel fields above the notes |

The event list (D) shows every event on the track with editable position, channel, data, and length. It shares selection with the piano roll. Each edit is one undo step.

## Record MIDI

Arm a track with its record key, or record into the selected track, then press R. From a stop, Bluestone begins
recording, after a count-in when **Pre** is lit in the top-bar transport. Count-in and the metronome start off;
click **Pre** to turn count-in on or off, and turn on the metronome to hear its clicks. Right-click **Pre** (or use
**Recording** in the inspector) to set the count-in from 1 to 16 bars; the length isn't saved between sessions. During
count-in the position display turns red and shows the count-in bars and beats: 1, 2, 3 by default, or 3, 2, 1 with
**Count to downbeat** enabled in the right-click popover. This changes only the display, not recording timing. With the
metronome enabled, count-in and metronome beats are audio clicks routed through Master; keep audio running and Master
audible to hear them. A count-in without the metronome is visual only. The metronome does not send MIDI.
**Click while playing** enables ordinary clicks during playback outside recording.
During playback, R punches in and out. Space stops and adds the take as one undo step.

Takes can merge with or replace existing material from **Recording ▸ Takes** in the inspector. With looping enabled, every pass is merged. MIDI thru plays the armed or selected track's output. External controllers can record on macOS (Core MIDI) and Windows (WinMM); MIDI input on Linux is not implemented yet. The computer keyboard works on every platform.

### Computer keyboard

Observed Caps Lock changes set computer-keyboard input on or off. The transport's keyboard lamp and plugin editor keyboard buttons also toggle this one global state; a manual choice lasts until the next observed Caps Lock change. When Bluestone can read Caps Lock at startup, it starts in that state. A Caps Lock cycle entirely outside Bluestone's observation cannot be detected. On Linux, input may wait for a system-state read. Notes that cannot be delivered at their original time, or input whose ordering becomes uncertain, are discarded with a warning; the keyboard lamp remains available. Right-click the transport lamp (or focus it and press Shift+F10) to see and step the octave and velocity, with the channel and last note. The middle row plays white keys (`A S D F G H J K L ; '`), and the row above plays black keys (`W E T Y U O P`). Z/X change octave and C/V change velocity.

The keyboard records, plays through devices, and appears in the MIDI monitor like another input. A note always releases on the channel and route where it began, even if selection changes while it is held.

## Tracks and the inspector

**New Track** creates a hybrid track whose audio already goes to the master. Add an instrument and play; no track type or route is required first. The track header names what plays it and warns about real problems such as notes with no instrument or a crashed plugin.

The inspector (I) edits the selection. With several tracks selected, compatible changes apply to all of them in one undo step and differing values show **Mixed**.

Selecting a mixer track also selects that track in the arranger and Inspector. The **Master** is independently selectable: selecting it leaves no arrangement track selected and shows the Master gain, pan, mute, solo, and chain in the Inspector. Selecting a track again restores that track's Inspector scope.

- **Track** shows the instrument, device count, audio destination, and send count; sends are managed in Mixer. A type appears only where it matters.
- **External MIDI** holds the current alpha's hardware output, profile, channel, transpose, program, and initialization workflow.
- **Connections** exposes the underlying event and audio routes for advanced work. A route can start at the track's chain input (before its devices), after any device, or at its output. The track output here taps the chain before its mixer fader and pan. To let another track's audio input listen to this track, choose **Track: _name_ · audio input** as the destination: the audio joins that track's own audio before its devices, without changing where either track outputs. A connection that would feed back (for example, two tracks listening to each other) is refused with a message.
- **Racks** manages device chains that several tracks can share.
- **Recording** selects MIDI input, take mode, count-in, metronome behavior, and MIDI thru. The audio click joins the Master after its device chain.

Group tracks show their members beneath them. Use the group's arrow to fold or unfold them.

## Device View and Browser

Open the Device View with E. To open the Master's chain, use the + in the Master's device well in the Mixer, or select an existing Master device there. A chain runs left to right between its input and output. Device panels provide parameters, bypass, plugin-editor and restart controls, and collapse buttons. Drag a panel by its name to reorder it; long chains scroll horizontally.

Each device is a card; the selected one is lit. Between devices, each point of the chain shows what is there: a narrow stereo LED ladder of the audio's level (by default the peak, or the average level with the peak held above it; see [Display settings](#display-settings)), and under it a small round MIDI light that glows while notes are held, stays dark when no notes are playing, and shows an empty ring where notes cannot pass. A junction measures at that point in the chain. For an audio or Master Out strip, the seam immediately before Out is pre-fader and Out reuses the strip's post-fader meter and clip state; rack and MIDI-only chains keep the chain-meter fallback. Hover a point to read it in words. Hovering it, or moving to it with the keyboard, shows a **+** over the lower end of its ladder (the MIDI light stays visible) that opens the Browser aimed at that gap, so the next device you insert lands there (Return or Space on a focused point does the same; click it again to cancel); right-click it for **Insert Device Here**, **Route from Here…**, and **Clear Clip**. A point that also sends its signal somewhere shows a small aqua tap at the top of the seam, level with the device headers; click it to see the connections.

A ladder that passes 0 dBFS lights its clip lamp. Click it, press Delete or Backspace on the focused point, or choose **Clear Clip** from its context menu to clear it. Alt-click a lit lamp, press Alt+Delete on the focused point, or choose **Clear All Clips in Chain** from its context menu to clear the chain's lamps and its mixer strip's lamp. The clip hold setting also controls automatic clearing (see [Audio and plugins](#audio-and-plugins)).

An audio track's Out is a compact view of its Mixer strip: pan, mute, solo, fader, meter, and output controls are shared with the Mixer. The seam immediately before it is pre-fader; the strip meter is post-fader. The ↗ button opens and reveals the strip in the Mixer. The Master chain has the Master strip and shows **Project out**. Rack and MIDI-only chains retain the Out meter card instead.

![Device View with its linked Mixer Out strip](images/device-chain-out-normal.png)

The linked Out strip at normal size ([compact view](images/device-chain-out-compact.png)). These rendered examples use simulated meter readings.

A **Note Source** or **Audio Source** brings signal from anywhere in the project into the chain at its place: click its source to choose a track or rack and the point to take (its input, after any of its devices, or its output), then choose **Mix** to add it to the chain's signal or **Replace** to use it instead. A plugin with a sidechain input, effect or instrument, shows an **SC** chip in its header; click it to choose what keys it. The source list only offers points that can be connected, and choosing one is a single undo step.

MIDI passes along the chain from device to device. A plugin that sends MIDI of its own (every MIDI effect plugin, and an instrument or effect such as a chord or arpeggio generator) replaces it: the devices after it get only what the plugin sends, including controllers and pitch bend, and none of what came into it. A plugin without a MIDI output, and every built-in device, passes the MIDI it gets on to the next device. A bypassed device passes everything through unchanged. A MIDI-sending plugin that stops working goes silent and releases its notes rather than passing its input on. Bluestone learns whether a plugin sends MIDI when it first starts, so the chain can change once then. Each MIDI light follows the notes at its own point, including plugin-generated notes during playback or while the transport is stopped and the plugin still runs. A processor's output light can go dark while its input remains lit; playing incoming keys does not light every downstream point.

An unlocked Device View follows the selected track. Lock it to keep its current track or rack visible. Use + beside the detail tabs for another Device View. Each Device View is a tab below the arrangement or, with **Detach to Window** from its tab's right-click menu or the ⋯ menu in its header, a window of its own; **Dock** (or closing that window) puts it back as a tab. A view that an older layout saved as collapsed, or whose detached window's monitor is missing, opens as a tab instead. E shows the Device View, bringing a hidden view back as a tab before it turns to a detached one. Several views of one chain share project device state but keep their own selection, collapse, and scroll state.

Open the Browser with Shift + B, its status-line toggle, or **View ▸ Browser**. Search or filter devices, plugins, and project racks. Drag a device to an exact gap in the Device View, or double-click/press Return to insert it into the most recently active Device View. Drop a Browser item over a device panel to replace that device in one undo step.

Drag a device from the Browser into empty arrangement space to create a track named after it, with that device already in its chain and audio routed to the master. Drop it on an existing track's header or arrangement lane (including its automation lanes) to replace **the whole device chain**, not its clips, automation, name, or track routing. The drop preview names the target and action in the track's visible area, including tall expanded automation. Undo restores the previous chain and routing in one step; a plugin that fails to start leaves the project unchanged. To add a device without replacing the chain, drop it into a gap in the Device View instead.

Whole-chain replacement captures the outgoing plugins' live settings for Undo, including opaque configuration not exposed as parameters and the last recoverable snapshot of a plugin that has crashed. A pending drop is refused if its plugin stops running or disappears in a rescan, its target changes, or a document is opened/recovered again, even if it is the same saved project. A refused drop leaves surviving plugins' live settings intact.

The current alpha exposes hardware profiles under **Hardware** with **Use on Track**, then edits transport details under **External MIDI**. The product roadmap replaces this split workflow with a unified hardware device; that future behavior is not implemented yet.

Workspace layout, open views, detached windows, locks, collapsed panels, and Browser state are stored locally per project and as defaults for new projects. They do not mark the musical project as edited.

## Audio and plugins

Open Settings with Ctrl/Cmd + ,. On a clean first launch, Bluestone starts audio on the system default output. In **Audio**, choose the output device, sample rate, buffer, and render-ahead sizes; **Test tone** verifies the output. Bluestone remembers your saved host and device choices and whether audio should start at launch, including a saved choice to keep audio off.

If no output is available, audio waits for a device; **Stop audio** cancels the wait. If audio settings cannot be read or saved, Audio Settings and Messages show a warning. Changes that cannot be saved apply only for the current session.

Physical audio input and recording are not implemented in the current alpha. Audio clips already present in a project can play, loop, stream from disk, use gain and fades, and route through the mixer and effects.

Open **Mixer** from the workspace toolbar or menu to show the track-owned mixer console. It can stay docked in the main window, hide (the toolbar's **Mixer** button brings it back), or detach to its own window. Each arrangement track has a strip identified by its track colour, number, name, and role. From top to bottom, an audio-capable strip shows its inserts and sends, a pan knob, square mute, solo, and record-arm keys, the gain (dB) and peak (dBFS) readouts, then the fader with a column of gain LEDs beside it and the level meter, and at the bottom a name plate with its output. MIDI-only hardware tracks show their MIDI destination and routing status without an audio fader or meter. The mandatory **Master** strip is pinned at the right and has gain, pan, mute/solo, meter, and optional device-chain controls. Track fader and pan automation, and project-level Master fader/pan/device automation, are saved with the project. Master-device automation is retained when a device is unavailable.

The insert well at the top of a strip lists its devices in order: up to three show, a free row's **+** adds a device, and **+N more** opens the rest. Each row's power glyph bypasses that device (Space on a focused device name does the same), and clicking the name opens the device. Under the well, a strip with sends shows how many; click it to edit them. A strip with none shows **+ Send** only while you hover over or focus it. Record arm is a view state only; it is not saved or undoable. On a short mixer the inserts collapse to a one-line summary. Clicking a Master insert opens the Master chain in a Device View.

The pan knob reads, for example, **L41**, **C**, or **R35**. The fader shares the meter's dB scale from −60 to +6 dB, so unity sits level with 0 on the scale; the arrow and Page Up keys still reach +24 dB. The gain LEDs beside it light up to the gain. On a focused fader or pan knob, Up/Down adjusts (Shift for fine steps), PageUp/PageDown takes larger steps, Home goes to the minimum, End goes to +6 dB (hard right on pan), and Delete, Backspace, or a double-click resets to the default. A reset is its own undo step. The mouse wheel adjusts the control under the pointer; Shift+wheel or a horizontal wheel scrolls the strips instead.

Each strip has one LED-ladder meter. The clip lamp on top lights when the signal goes over 0 dBFS; while it is lit, the meter becomes a **Clipped – click to reset** button. In the mixer meter settings, **Clip indicator hold** offers 1, 2, or 3 seconds (the default), or **Until cleared**. Each new over-level sample restarts the hold from that event; the falling held peak does not restart it or re-light a cleared lamp.

An ungrouped track's **Output** goes to Master; a grouped track's Output goes to its parent Group. **Send** routes copy audio to FX returns, before or after the source fader and pan. FX returns sum incoming sends at their chain input, process them through the chain once, then route through their strip to Master or a parent Group. Groups sum their direct members and process the sum through the Group chain and strip. Advanced **Internal** routes are available in Connections for device taps, Note and Audio Sources, track audio inputs, and sidechains; they do not replace the ordinary Output or Send routes. Master devices run in chain order before the Master fader and pan.

Removing a track from a Group or deleting its Group restores the track's parked routes where they still validate. Routes that cannot be restored remain inactive and produce a warning; they are not silently retargeted. Changing a MIDI-only track to an audio-capable type adds its required active Output while preserving existing taps and parked routes.

The mixer meter selector offers **Peak + RMS** (default: post-fader peak falling at 20 dB/s plus RMS with a 300 ms time constant), **VU** (average-rectified level with 300 ms ballistics), **K-20**, **K-14**, **K-12**, and **LUFS-S**. VU's application-local reference ranges from −36 to 0 dBFS (default −18 dBFS); it is not an acoustic SPL calibration. K-System 0 references are −20, −14, and −12 dBFS, respectively, and are not room calibrations. LUFS-S is ungated short-term loudness with standard stereo channel weighting over a trailing 3 seconds of K-weighted audio. It shows a warming-up/not-ready state until three seconds of valid samples are available and after a discontinuity. The mode changes the meter's scale and ballistics, not how many meters a strip has. The meter has a column for each channel; in **Peak + RMS**, bright LEDs fill to that channel's RMS, and a dimmer extension reaches its peak. A separate lightened cell marks the held peak. If RMS is above the falling peak, a thin marker line (white by default) marks the peak within the bright fill; **Settings ▸ Display ▸ Peak marker** turns it off or changes its color. Meter mode and VU reference are application-local preferences, not project data, and do not change the Device View's meters.

The strip fader remains authoritative for track gain. A hand-off from the strip fader to bx_console AMEK 9099 remains deferred: no verified VST 3 class ID, parameter ID, parameter range, or normalized-to-dB conversion has been established. No vendor-specific mapping is supplied or implied, and naming the plugin does not imply vendor endorsement.

Scanned VST 3 and CLAP plugins appear in the Browser. The system and per-user scan folders are listed in [plugin-hosting.md](plugin-hosting.md#the-plugin-library-and-the-plugins-view). **Settings ▸ Plugins** rescans, reports modules that failed, retries quarantined modules, chooses how plugins share worker processes, and enables automatic restart.

A plugin editor opens in a separate worker-owned window. Unpinned editors follow the selected track by hiding and showing without restarting; pinning keeps one visible. The keyboard button reflects and toggles the global computer-keyboard MIDI state. While it is on, supported macOS and Windows editors send their keys to Bluestone; turn it off to type into the plugin. Linux plugin editor input is not forwarded, and Caps Lock changes inside those editors are not observed; see [issue 152](https://github.com/djflan/Bluestone/issues/152). Linux does not explicitly return focus to Bluestone after an editor closes; see [issue 153](https://github.com/djflan/Bluestone/issues/153). The strip across the top of the editor window has the same controls as the device panel: **Bypass**, **Pin**, and the keyboard button. Editor windows stay above Bluestone's window while you work in Bluestone, and drop behind when you switch to another application. If a worker crashes, affected devices report it and can restart from their saved state while the main application remains open.

Plugins run with the user's full permissions. Worker processes isolate crashes, not file or network access; see [SECURITY.md](../SECURITY.md).

## Display settings

Bluestone's colors come from its theme, **Slate Studio**, shown at the top of **Settings ▸ Display**. Slate Studio is the default color theme; it is not the design language. The indicator gradients, MIDI light, and peak-marker color below are part of the theme: changing one saves it into the theme. **Reset theme** (after you confirm) puts every color, gradient, MIDI light, and peak marker back to how Slate Studio ships. The theme is saved as `themes/slate-studio.json` in Bluestone's settings folder. The former `themes/dark-sodalite.json` is not read or migrated; custom colors or gradients stored only there are not restored. Bluestone manages the new file; editing it by hand is at your own risk, and if Bluestone can't read it, it uses the default Slate Studio theme and says so in Messages. The file also carries identifying metadata: `name`, `description`, and `author` (`Dan Flanigan`). For Slate Studio, `description` is "Dark slate surfaces and vivid signal accents for a professional studio workspace." These metadata fields identify the theme; they are not display controls. The `about` field remains the generated Settings warning text.

Under **Settings ▸ Display ▸ INDICATOR COLORS**, choose one of three independent color gradients: **Mixer meters**, **Device chain** (the meters between devices and on the Out card), and **Gain LEDs** beside the faders. Select an indicator tile or use the **Mixer / Chain / Gain** selector to edit that family's gradient, from the bottom of its scale to the top. Select a stop by its handle, then open its color chip to open the **Color picker**. It has a continuous hue/saturation wheel, a brightness fader, **NEW / WAS** color previews, a **Color (hex)** field, and solid preset color tiles. Hue runs around the wheel and saturation runs from the center to the rim; the brightness fader darkens the wheel.

Picker changes preview live while preference saves are held. **Apply** keeps the color; **Cancel**, Escape, or clicking outside the picker restores the original without saving the preview color. Leaving the page, selecting another indicator, or closing Settings also cancels. An incomplete or invalid hex value does not change the preview and disables Apply until six valid hex digits are entered.

Drag a handle, or focus it and press Left or Right, to change where its color begins; two stops at the same place make a hard edge. Mixer and chain gradients show a dB ruler and let you enter the selected stop in dB; arrow keys move one dB, Shift jumps to the next ruler mark, and Shift-drag snaps to marks. The Gain gradient uses percentages instead (1%, or 5% with Shift). **Mark 0 dBFS on Peak + RMS meters** toggles the notch on chain meters and on Mixer meters in Peak + RMS mode; other modes use different scales. **Add stop** adds one in the widest gap (up to eight), **Remove stop** removes the selected one (two always remain), and **Reset to default** resets only that gradient: pale blue through teal, cyan, violet, and purple to pink for mixer and chain meters, violet-to-rose for gain LEDs. **Device chain** also offers **MIDI light**, a single color whose chip opens the same picker and has its own **Reset to default**; it is not a gradient. The selected stop and MIDI light also have hex fields and swatches on the page for direct edits. Clip lamps stay fixed red, outside the gradients. Gradients and the MIDI light saved by versions before themes are not carried over; each starts from Slate Studio's default.

Under **LEDS**, **LED glow** (on by default) gives lit LEDs a realistic light: gain LEDs have a hot core and a lens highlight, meter cells pool light on the well with the top three lit cells of each column brightening toward the top, and clip lamps, the **M**, **S**, and record keys, power buttons, MIDI lights, transport lamps, knob arcs, and fader marks glow too. **Glow strength** sets how bright that light is, from 0% to 200% of the default (100%). Turning **LED glow** off skips the glow drawing altogether, which saves work on a slower computer; LEDs still light, and the meters' top cells are still a little brighter.

The **LED fade** and **LED warm-up** check boxes are both on by default and can be cleared independently. Warm-up softly lights meter cells and gain LEDs over about 20 ms; held peaks, clip lamps, MIDI indicators, and lit keys light immediately. Fade softens the return to dark: about 90 ms for meter cells and held peaks; 140 ms for gain LEDs, clip lamps, the Device chain MIDI light, the transport's MIDI input lamp, and the computer keyboard's note light; 60 ms for lit keys, including the transport's Play, Record, and mode lamps; 300 ms for the go to start and back and forward one bar lamps after a press; and 600 ms for Panic after it fires. This is display motion only: it does not change the measured levels, peak hold, clip latch, or audio. It sits on top of the meters' existing fall.

**Beat lamps** sets how the bars under the transport's position follow the count. **Trail**, the default, holds the current beat's bar lit and fades each passed bar over three beats at the current tempo, leaving a trail behind the count. **Flash** lights each bar as its beat hits and fades it over 0.45 seconds while the transport rolls; when stopped, the current beat's bar stays lit. With LED fade off or Reduce motion on, the bars switch instantly and the current beat's bar stays lit. The trail length is fixed at three beats. Flash retriggers when playback crosses a beat boundary, including a loop wrap to the same beat number.

LED fade and LED warm-up behave as off when the operating system requests reduced motion: macOS uses Reduce motion, and Windows uses its client-area animation preference, read at startup and when the main window becomes active. After changing that system preference, return to Bluestone to refresh it. Linux's system preference is not currently detected, so the two check boxes decide alone; Linux desktop preference detection is tracked in [issue #156](https://github.com/djflan/Bluestone/issues/156). If Bluestone can't read a supported system preference, it reduces motion. Under **Device View**, **Levels show** chooses whether the meters between devices and on the Out card follow the peak alone (the default) or the average level with the peak held above it. A previously saved choice is preserved. These settings, like the theme, are saved on this computer, not in the project. If they can't be saved (for example, a read-only settings folder), they still apply until you quit, and a warning appears in Messages.

## Status line and messages

The status line at the bottom of the window says what Bluestone is doing: opening or saving a project, importing or exporting, scanning plugins, opening the audio device, or waiting for a lost one to return. A moving bar beside it means the work is still running; when several things run at once it shows the newest and how many more. When nothing is running it shows the latest message. Click it to open **Messages**, which records how each activity ended, how long it took, and any warnings or errors.

## Menus and accessibility

macOS uses the standard application menu bar. Windows and Linux show the same menus in a menu bar at the top of the window (with Settings and Exit in File); Alt plus the underlined letter opens a menu.

Primary controls have screen-reader names, and statuses use words and icons rather than color alone. Screen readers announce changes to the status line politely, at most a few times a second. Custom-drawn arrangement and editor surfaces describe their gestures as a whole rather than exposing each event as a separate accessibility element. Platform accessibility verification is ongoing.

## Hardware checks

The [manual hardware test plan](hardware-test-plan.md) records workflows that require a real instrument, interface, plugin editor, speakers, or a person observing behavior. Automated coverage must not be presented as physical verification.
