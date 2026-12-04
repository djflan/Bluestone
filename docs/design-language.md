# Signal & Surface: the Bluestone design language

Bluestone is a studio for making music, ready for the session. The device chain presents instruments, processors,
plugins, and hardware as distinct pieces of working gear, with their signal paths and controls clear at a glance.
This guide defines the visual language that gives every device a considered presence while making the whole
workspace feel like one professional studio. Signal & Surface describes the relationship: signal is visible and
meaningful; surfaces are precise, legible, and ready for hands-on work.

This guide is normative for visible UI ([ADR 0052](adr/0052-design-language.md)). Colors and gradients live in the
theme and `src/dotnet/Bluestone.Desktop/Theme/Tokens.axaml`; this guide names them by token key and never repeats
their values. **Slate Studio** is the default color theme ([ADR 0053](adr/0053-themes.md)), separate from the
Signal & Surface design language.

![Current workspace with the top-bar transport and a populated device chain](images/identity-r6/workspace-current.png)

## Quick-start checklist

Before you open a pull request with a visible change, check each item:

1. Every color, font, size, radius, height, shadow, and duration comes from a token key. No raw values.
2. You reused a control or style class from the [catalog](#9-control-catalog) before writing a new one.
3. Color means something (selection, state, track identity, or signal kind), and it is never the only cue.
4. Light marks real, live state only.
5. Geometry is fixed: controls and panels do not move, resize, or reflow on hover or selection; arrangement auto-scroll
   during playback is the intentional viewport exception.
6. Text uses the type ramp; changing values use `Font.Mono`, except ruler numbers, which currently use `Font.Ui`.
7. Every [state](#10-states) is defined: rest, hover, pressed, focus, selected, disabled, and offline or error where
   they apply.
8. Every focusable control shows a visible focus ring, and every icon-only control has a screen-reader name.
9. Copy is US English, sentence case, in a musician's words.
10. You looked at the change in the running app at compact and normal window sizes, and the PR shows it.

## Authority and change

- **ADRs decide.** This guide states the rules and the intent. The theme and `Tokens.axaml` hold the values.
- **When the guide and the code disagree**, the same pull request fixes whichever is wrong.
- **Keep it true.** A pull request that adds, renames, or removes a token, a theme member, or a public control in
  `Controls/`, or that changes a rule here, updates this guide in the same pull request. UI tests fail when a token or
  control named here no longer exists, or a control is missing from the catalog.
- **Tiers.** Work inside this language is material or routine UI
  ([governance](../.github/skills/team/references/governance.md#ui-change-tiers)). Changing the language itself (a new
  principle, material, control family, or theme direction) is directional and needs the maintainer's approval.

## 1. Principles

1. **Lit means live.** Light reports real state: signal, notes held, armed, selected, latched, clipping. A musician who
   learns that light always means something never misses the light that says "you're clipping."
2. **Ready for the session.** The musician opens into a working studio, not a setup task. Devices, signal paths, and
   familiar controls are ready to use. Real signal and active state bring the workspace to life; its hierarchy and
   legibility hold up through long sessions.
3. **Hardware honesty.** Controls behave like what they look like and report the truth: measured levels, real units,
   no faders that do nothing. When something can't work, say so in words.
4. **Fixed geometry, muscle memory.** Panels, strips, rows, and keys keep their size and place, and numbers keep their
   width. Mid-take, a musician hits **S** without looking.
5. **Every device wears the same panel.** Bluestone devices, plugins, and hardware share the same cards, junctions,
   and controls. A Bluestone-only studio looks exactly as finished as one full of gear.
6. **Precision you can read.** Monospaced values, labeled scales, dense but legible layouts. Fine adjustment is
   always available (Shift-drag, arrow keys, and a typed value where a field is offered).
7. **Progressive depth.** The common path is immediate and clear; deeper control is one clear step away, never in the way
   ([product vision](product-vision.md#progressive-depth)).
8. **A professional finish everywhere.** Edges align to the pixel grid, spacing follows the scale, every state is
   designed. A small dialog gets the same care as the mixer.

## 2. Materials

The interface is built from a few materials, darkest to lightest:

| Material | Tokens | Use |
|---|---|---|
| Well | `Console.Well`, `Surface.Sunken` | The deepest cut: readouts, meter beds, insert lists (`RecessedWell`) |
| Gutter | `Console.Gutter`, `Surface.Field` | Recessed strips that hold glyph keys and fields (`GutterPanel`) |
| Bed | `Console.Bed` | What console strips and device cards sit on |
| Base | `Surface.Base` | The workspace: lanes, editors, page backgrounds |
| Panel | `Surface.Panel`, `Surface.Chrome` | Panes, headers, bars, strips, and device cards |
| Raised | `Surface.Raised`, `Console.Key` | Keys, buttons, and headers that stand above the panel |
| Overlay | `Surface.Overlay`, `Overlay.Scrim` | Popovers and menus over the workspace |

- **Hairlines, not floating cards.** Regions are divided by `Line.Divider` and `Line.Border`, not by gaps and shadows.
  The device card is the one panel with a drop shadow; popovers use `Shadow.Popover`.
- **Cut in, don't stack up.** A readout, meter, or glyph group is cut into its panel (well or gutter), not placed on top
  of it in a box.
- **Light from above.** Bars and headers are faintly lit from above (`Gradient.Bar`, `Gradient.Header`); a panel's
  sheen is `Console.SheenAlpha` at most. Never more.

## 3. Color roles

Color is reserved for meaning. Every hue on screen answers "what does this tell me?"

| Role | Tokens | Means |
|---|---|---|
| Accent | `Accent`, `Accent.Hover`, `State.Selected`, `State.SelectedSubtle` | Selection, focus, and "on" for interface toggles |
| Signal | `Signal.Note`, `Signal.Instrument`, `Signal.Audio`, `Signal.Other` | What a device works on |
| Track | the track colors (`Track.Swatch1Color` to `Track.Swatch8Color`) | Which track something belongs to |
| State | `State.Warning`, `State.Error`, `State.Success`, `State.Offline` | Health and problems, always with words or a glyph |
| Transport | `Key.Record.Face`, `Key.Cycle.Face`, `Track.Mute`, `Track.Solo`, `Transport.MidiLamp` | Record, loop, mute, and solo: the colors musicians already know; amber for incoming MIDI |
| Level | the theme's meter gradients; `Console.Clip` | Signal level, low to high; the clip lamp is one fixed color, never part of a gradient |
| Text | `Text.Primary`, `Text.Secondary`, `Text.Muted`, `Text.Disabled` | Hierarchy: primary content, supporting labels, optional detail, unavailable |

![Slate Studio's color roles](images/design-language/design-specimen-colors.png)

Rules:

- **Never add a hue without a role.** A new color needs a token, a role in this table, and a reason.
- **Color is never the only cue.** Mute, solo, arm, offline, error, and signal kind also carry a glyph, a letter, or a
  word.
- **Role dots stay.** Source-role dots remain as compact cues beside named sources; they do not replace labels.
- **Accent means the interface; signal colors mean the music.** Don't use the accent to mark a device, or a signal
  color to mark selection.
- **The meter gradients belong to the theme**, and the musician can edit them in Settings ▸ Display. Draw levels through
  `Theme/MeterGradient.cs`, never from fixed colors.

## 4. Illumination

Lit things behave like real light, restrained and purposeful.

- **Lit versus unlit.** An indicator LED or meter cell that is off keeps `Console.UnlitAlpha` of its color, so the
  musician can see what *could* light. Ordinary tool-button glyphs use the readable idle treatment below instead.
- **Icon-only buttons are glyph lamps.** Their faces stay quiet and enabled idle or off tool glyphs use `Text.Secondary`;
  hover brightens the idle glyph to `Text.Primary`, and a pressed action or active toggle lights in `Accent` in its own
  shape. The light follows the LED transition settings; disabled glyphs use `Text.Disabled` without additional dimming.
  Keyboard focus keeps its
  visible ring. Transport and other semantic indicators retain their own colors and unlit treatment. Keep the targets and
  glyph centers fixed.
- **Glow only through `Theme/Glow.cs` and `Theme/LedLight.cs`**, at `Console.GlowAlpha` and `Console.GlowReach`, and
  always honoring the musician's **LED glow** setting and **Glow strength**. Glow strength includes off.
- **LED ladders** (`LedLadderMeter`, `GainLedGutter`) light cell by cell; they never draw a smooth bar.
- **Lit keys light their whole face.** A latched `SquareKey` shows its state across the face (`Key.Accent.Face`,
  `Key.Record.Face`, `Key.Solo.Face`, `Key.Cycle.Face`) with a lit rim and `Key.LitInk` glyphs. No side LED.
- **Focus lighting.** Only the selected device panel is lit (`DevicePanel.SelectedFill`); the rest stay calm.
- **A selection halo is not light.** `Shadow.AccentGlow` marks a selected tile or open chip; it is not an LED and
  doesn't follow the glow setting.
- **Never glow** text, panels, borders, or anything idle.

## 5. Typography

- **Fonts are fixed** and shipped with Bluestone: `Font.Ui` (Inter) for the interface and `Font.Mono` (JetBrains Mono)
  for changing values, time, and hex values, both with Noto Music for musical symbols. Use the tokens, never a font
  name. Ruler numbers currently use `Font.Ui`; comparing UI and monospaced ruler numbers is deferred. There is no font
  choice.
- **The UI ramp:** `FontSize.Micro`, `FontSize.Caption`, `FontSize.Small`, `FontSize.Body` (the default),
  `FontSize.Title`, `FontSize.Heading`. Nothing between the steps.
- **The console ramp** (`Console.FontSize.Caption`, `Console.FontSize.Scale`, `Console.FontSize.Route`,
  `Console.FontSize.Value`, `Console.FontSize.Name`) is for dense technical scales wherever appropriate, not just
  mixer strips and device panels. Keep the text readable, meet the contrast floor, and do not make a small console
  caption the only label for a control.
- **Hierarchy by weight and color**, not by size alone: a title is `Text.Primary`; supporting text is `Text.Secondary`.
![The interface and console type ramps](images/design-language/design-specimen-type.png)

- **Section captions** may be small caps or capitals as a style (for example **INDICATOR COLORS**); screen-reader names
  stay in sentence case.

## 6. Spacing, density, and geometry

- **The spacing scale:** `Space.XXS` and `Space.XS` inside a control; `Space.S` and `Space.M`
  between sibling controls; `Space.L` between groups; `Space.XL` and `Space.XXL` between sections and at page margins.
  Use the named `Inset.*` thicknesses for panel, section, header, and row padding.
- **Standard heights:** `Height.Control` for controls, `Height.Compact` for dense rows of controls, `Height.Row` for
  list and track rows, `Height.Header` for pane headers, `Height.EditorTabRow` for the editor
  tab row, `Height.EditorHeader` for an editor's tool row, `Height.TopBar` and `Height.StatusBar` for the bars, and
  `Height.TransportUnit` for the transport's frame inside the top bar (`Height.TransportInterior` for its readouts).
  Bar and header heights are always set by these keys, never as literals in a view.
- **Low-profile headers.** A pane header is a flat band of the pane's own surface, `Height.Header` tall, with one
  `Line.Divider` rule under it and no other rules; groups in a header are set apart by space. Pane titles
  ("Inspector", "Browser", and "Settings" in `TextBlock.dockTitle`, and the arrangement's "Tracks") are sentence
  case, `FontSize.Small` semibold in `Text.Secondary`, and sit level on one rule across the window. Inspector,
  Browser, and Settings lead with a small identifying icon (`PathIcon.dockGlyph`: `Icon.SizeSmall` in
  `Text.Primary`); the icon is optically aligned with the visible letterforms, not the full text line box. A Device
  View's header sits unruled on the chain's own surface. Detail tabs are words without icons; the current tab is
  accent and weight, not a filled cell.
- **Quiet labels are still read.** `TextBlock.muted` and `TextBlock.label` are `Text.Secondary`, never `Text.Muted`;
  a well's caption is sentence case at `FontSize.Caption`. Chrome that only repeats what is shown
  elsewhere is hidden by a style rather than shrunk: the track number, a ready track's status line, and the status
  line's MIDI output and input names.
- **Side panes.** The Inspector and Browser are fixed and equal, `Width.SidePane` (240) each, and run the full height
  from the top bar down to the status line. They have no resize handle; a width saved by an older
  layout is ignored. A hidden pane leaves no strip (there are no border rails); it comes back from its toggle at the
  status line's left or right end, its shortcut (I, Shift+B), or the View menu. Only the detail
  region resizes, by its top edge.
- **One-row transport in the top bar.** The transport has one continuous recessed frame, not separate counter or
  tempo wells. It never wraps: no **More**
  flyout and no control that drops out at a width. This is the selected direction in
  [issue #148](https://github.com/djflan/Bluestone/issues/148), round 5 concept 03, "All lamps", with adaptive
  stress-test card 03 sizing.
  - **Lamps.** Every transport control is a lamp button: no frame, fill, or outline at rest or when lit. The glyph is
    the lamp, lighting in its state color when on and throwing the same LED light as the meters and keys
    (`Theme/LedLight.cs`: spill and bloom, baked in the glyph's own shape, fading with it; `Lamp.LineLight` for line
    glyphs, `Lamp.SolidLight` for solid ones). Beat bars light the same way (`Transport.BeatLight`) and fade smoothly
    rather than in an LED's eight steps. Settings ▸ Display ▸ **Beat lamps** picks how they follow the count
    (`MainViewModel.TransportBeatFade`). **Trail** (the default): the current beat's bar holds lit, and once the count moves
    on it fades over three beats at the tempo, a comet-like trail of dimming bars. **Flash**: while rolling, each bar
    flashes as its beat hits and fades over 0.45 s; stopped, the current beat holds lit. Both are instant with LED fade
    off or under Reduce motion, when a flashing bar simply holds lit for its beat. Flash retriggers when playback
    crosses a beat boundary, including a loop wrap to the same beat number. The Trail length is
    fixed at three beats (`MainViewModel.TransportBeatTrailBeats`). Hover and press give a soft fill, and keyboard focus
    keeps its ring. Play becomes Stop in the same target while playing, recording, or counting in. Record glows red during
    count-in and recording. Go to start sits just left of Play; it and back and forward one bar are permanent momentary lamps:
    hover brightens the glyph, and a press lights it, holding a moment after release (`Motion.ActionFlash`) so even a
    quick click visibly lights; a mode lamp stays lit while its mode is on. Loop, metronome, Pre (count-in), and the
    computer keyboard are small illuminated icons in the same unit. The MIDI input light is status-only, not a mode:
    an unframed lamp that lights amber (`Transport.MidiLamp`, shipped equal to `Signal.Note`) on incoming MIDI, so it
    never reads as a cyan mode lamp. Panic follows it past a short hairline divider (`Height.TransportLampDivider`), as a
    full-size lamp button with a centered warning-triangle glyph: muted and unlit at rest, red on hover, and glowing red
    briefly when fired (`Motion.PanicFlash`), from the button or its shortcut. The Settings gear at the far
    right uses the same unframed glyph language and lights cyan while its panel is open.
    Every lamp keeps its focus-visible feedback.
  - **Readouts and editing.** Tempo sits above the time signature, both left-aligned, in one shared edit target. Activating it opens
    labeled tempo/meter fields; Enter commits, Escape cancels, and keyboard focus returns to the target. The loop-range
    readout stays visible beside the loop lamp as the loop's start and end bar positions ("5-9"), or "–" when no range is set. It
    is sized to its text, so a short range sits right by its lamp; it changes only when the loop is edited. The keyboard
    lamp shows no octave.
    A lamp's settings never get a second button: right-click the lamp, or focus it and press Shift+F10 or the menu
    key, to open a compact popover anchored to it (`FlyoutPresenter.transportPopover`, at most
    `Width.TransportPopoverMax` wide): loop start and length, a 1–16 count-in bar grid, or the computer keyboard's
    octave and velocity steppers with channel and last note. Opened from the keyboard, focus moves into the popover and
    returns to the lamp when it closes. Open popovers follow the transport when resizing.
  - **Counter and segments.** The counter box's width depends on the meter and layout, not on the current beat, text
    length, or play state. The layout is compact when the window is narrower than 1280 DIP. Approved target widths are
    170 px at normal (1440) and 110 px at compact (1040) for 1–8 beats; 188 px and 128 px for 9–12; and 188 px and
    150 px for 13–16 (`Width.TransportCounter.*`). Beat segments share the box's inner width and stretch or shorten
    with it; a meter over 16 beats shows 16. Below the 1040-DIP minimum window width, the Inspector and then Browser
    collapse to preserve usable arranger space; both remain reopenable from the status bar or View menu.
  - **Extreme text.** Position, elapsed time, tempo, and meter shrink to fit their boxes, so they never widen, clip, or
    move another control. The loop-range readout is the one exception: it is sized to its text, so a long range widens
    the transport rather than shrinking, and it changes only when the loop is edited.
    During count-in, the elapsed-time text is replaced by the count-in label at normal width; compact width keeps
    the red position and beat indication without adding the label. At compact width elapsed time is hidden from the
    row and stays in the counter's tooltip, which always carries it. Count-in stays recognizable from the red
    position and beat indication.
- **Hit targets.** New and changed clickable controls are at least `Size.HitTarget` (24×24), header keys
  (`Button.tool.small`) included. A small key (`Size.ToolTiny`) keeps its visible plate and pads its hit area around it,
  overhanging its bar by `Inset.HitTargetOverhang` if it must. Older controls still below it (a bare `Button.tool.tiny`
  such as a search field's clear key, `Button.compact` at `Height.Compact`, 16 px `SquareKey`s, the mixer's micro rows)
  are known exceptions to bring up, not a precedent.
- **Hideable chrome.** Chrome that a style may hide or quieten (the `GutterPanel` well via `ShowWell`, the chain
  junction's optional caption via `ChainJunction.ShowCaptions`, which no product view currently sets, project-state,
  plugin-badge, and Suggested text) is shown by a style class, never a local `IsVisible`. A hidden control leaves the
  accessibility tree with its name, so what it said must stay reachable from a visible element: its tooltip, name, or
  help text. The status line's help text names the MIDI outputs and input; the transport's unlabeled input lamp has
  its own automation peer; a Browser row carries its detail on the item (tooltip and help text).
- **Fixed instrument geometry.** Device panels have one height (`DevicePanel.Height`) and a few widths
  (`DevicePanel.CollapsedWidth`, `DevicePanel.SmallWidth`, `DevicePanel.MediumWidth`, `DevicePanel.LargeWidth`), with
  one header height (`DevicePanel.HeaderHeight`) and one seam between cards (`DevicePanel.Gap`, 18). Mixer strips
  have one pitch (`Mixer.StripWidth`) and stack fixed bands so every strip's controls line up across the console. These never stretch to fill space.
- **Dense, not cramped.** Bluestone is a professional tool and shows a lot at once, but every element keeps its scale
  spacing. Avoid airy web-style padding and large rounded cards.
- **Two sizes to check:** compact (1040×640) and normal (1440×900). Both must work; 1320×850 is an additional
  stress check. The mixer folds its bands by the `Mixer.RoomyStripHeight` and `Mixer.FullStripHeight` tiers rather
  than shrinking text.
- **Pixel grid.** Hairlines and edges align to physical pixels after top-level scaling, not merely to whole DIPs
  (see `Controls/ConsolePaint.cs`).

## 7. Radii, lines, and shadows

- **Radii:** `Radius.Small` for chips and small keys, `Radius.Control` for controls, `Radius.Panel` for panels and
  popovers, `Radius.Round` for pills and round lamps, `Radius.None` where regions meet. Precision-milled corners are
  small; don't round more.
- **Lines:** `Line.Divider` between regions, `Line.Border` around controls, `Line.BorderStrong` for emphasis,
  `Line.Edge` for the lit top edge of a raised surface.
- **Shadows:** `Shadow.Popover` for things lifted over the workspace, `Shadow.Inset` for readouts cut into a panel,
  `Shadow.Focus` for focus, `Shadow.AccentGlow` and `Shadow.AccentGlowTight` for selection halos. No other shadows.

## 8. Iconography

- Icons are drawn on a **16-unit grid** as `StreamGeometry` resources in `Theme/Bluestone.axaml` (`Icon.Play`,
  `Icon.Mixer`, …). Filled by default; outline icons use `PathIcon.stroke`.
- Sizes come from `Icon.SizeSmall`, `Icon.SizeMedium`, and `Icon.SizeLarge` only.
- Icons are **monochrome** (`Control.Foreground`); they take a color only to show state (for example a lit transport
  glyph). No third-party logos, icons, or product artwork ([TRADEMARKS.md](../TRADEMARKS.md)).

### The brand mark

The Bluestone mark is not an icon in this sense: it is fixed brand artwork, decided by
[ADR 0054](adr/0054-f7-brand-identity.md).

- **Where:** the splash, About, window, taskbar, and Dock icons, and the README. Never on a working surface.
- **One source:** every brand color and art parameter lives in `Brand/F7Art.cs`, and the mark is drawn only by
  `Brand/F7Mark.cs` (or written as SVG by `Brand/F7Svg.cs`). Brand colors are not tokens and never follow a theme.
- **The stone is borderless:** six facets, each with its own gradient; no outline, shell, or frame. The thin white
  perimeter style exists for comparison only.
- **Light, not lines:** edge light, the rim, bloom, and the corona come from the mark's light settings. Never draw a
  stroke round it.
- **Small sizes** use the flat facet colors that `F7Mark` draws at icon sizes; don't scale down the full mark.
- **New brand assets** come from `BrandRenderSheet`, not external tools.

## 9. Control catalog

Reuse before you build. Use stock Fluent controls (`ComboBox`, `TextBox`, `CheckBox`, `NumericUpDown`, menus) on forms
and settings pages, where they are restyled globally; don't restyle them per view. Use Bluestone controls on instrument
surfaces: the mixer, device panels, and transport. A new control needs a reason the catalog can't meet, a contract
(purpose, states, keyboard and precision input, sizes from tokens), and a review by Max and Iris.

![The console's controls and the restyled stock controls in their states](images/design-language/design-specimen-controls.png)

| Control | Use it for | Don't use it for |
|---|---|---|
| `GutterPanel` | Recessed strips of chromeless glyph keys (toolbar, tool groups) | Forms or content panes; the transport's consolidated frame |
| `RecessedWell` | Readouts, meter beds, insert lists | Editable fields (use `TextBox.field`) |
| `DeviceCardPanel` | Device cards in a chain, with the lit selected state | Generic cards; Bluestone has none |
| `ConsoleStripPanel`, `TrackFooterBand` | A console strip's face; its track-color name plate | Anything outside the console |
| `SquareKey` | Mute, solo, record-arm, and monitor keys | Mode switches (use `TextKey`); the transport, whose toggles are styled buttons with `LedFade` glyphs inside its consolidated frame |
| `TextKey` | Labelled mode switches (Auto, Limiter) and page actions | Picking one of several options (use a segmented choice) |
| `PowerGlyph` | Enable and bypass | Ordinary on/off settings (use `CheckBox`) |
| `Knob`, `PanKnob` | Device parameters; a strip's pan | Values that must be typed exactly (add a field) |
| `ConsoleFader`, `GainLedGutter`, `LedLadderMeter`, `ConsoleScale` | Gain and level on the console's dB taper | Non-dB values or progress (use `ProgressBar`) |
| `ChainJunction`, `ChainOutMeter`, `ClipLamp` | Device-chain seams and the Out boundary; the seam before an audio/Master Out strip is pre-fader, while that strip and its clip lamp share the post-fader Mixer state. Without a Mixer strip, Out reports the chain output. Alt-click clears every clip in the chain. | Controls unrelated to the chain boundary or Out |
| `LedFade` | A single glyph blending idle to lit for icon-only tools, or a lit glyph over its dark twin where a control needs two faces | Controls that draw their own fade |
| `LedBar` | A lit rounded bar, such as a transport beat segment, that throws the same LED light as the meters and keys | Levels or progress (use `LedLadderMeter` or `ProgressBar`) |
| `IndicatorPreview` | A still sample of an indicator family in Settings ▸ Display | Live meters |
| `ColourPicker`, `ColourPickerPopup`, `ColourWheel`, `BrightnessFader` | Editing one theme color | Choosing among fixed options |
| `TimelineView`, `RulerView`, `PlayheadOverlay`, `PianoRollView` | The arrangement and editors | Other views |
| `ResizeHandle` | Resizing the detail region by its top edge | The fixed side panes; splitters inside a panel |
| `StoneMark`, `MarbleSlab` | The brand: splash and About only. Both draw from the F7 brand definition in `Brand/` (`F7Art` for every brand color and art parameter, `F7Mark` for the mark, `F7Svg` for vector export); brand colors are fixed artwork, not tokens | Any working surface |

Painting and support types, used by the controls above and not placed directly: `ArcKnobPaint`, `ConsolePaint`,
`ConsoleRail`, `MixerRail`, `MixerValueControl`, `LedLevels`, `LedMotion`, `LadderLevels`, `SignalLevelMetrics`,
`SignalDescription`, `TimeGrid`, `ColourHsv`.

**Style classes** in `Theme/Bluestone.axaml` are the shared vocabulary:

- **Layout:** `Border.pane`, `Border.bar`, `Border.header`, `Border.hairline`, `Border.separator`, `Border.chip`,
  `Border.badge`, `Border.lcd`, `Border.segmented`, `Border.dockHeader`, `Border.viewHeader`, `Border.statusBar`,
  `Border.transportBar`, `Border.transportCounter`, `Border.transportChip`, `StackPanel.transportRow`.
- **Text:** `TextBlock.title`, `TextBlock.dockTitle`, `TextBlock.overline`, `TextBlock.secondary`, `TextBlock.muted`,
  `TextBlock.label`, `TextBlock.caption`, `TextBlock.micro`, `TextBlock.fieldLabel`, `TextBlock.fieldValue`.
- **Buttons:** `Button.raised`, `Button.ghost`, `Button.link`, `Button.primary`, `Button.danger`, `Button.tool`,
  `Button.tool.glyph` (icon-only lamp), `Button.value`, `Button.compact`, `Button.swatch`.
- **Choices and fields:** `RadioButton.tab`, `RadioButton.segment`, `Expander.section`, `ListBox.dense`,
  `TextBox.field`, `TextBox.cell`, `TextBox.inline`, `TextBox.lcd`, `PathIcon.stroke`, `StackPanel.emptyState`.

Classes prefixed `mixer`, `chain`, `source`, `settings`, or `sc` belong to one view. Don't reuse them elsewhere; promote
a pattern to a shared class (and this list) when a second view needs it.

## 10. States

Every interactive control defines each state that applies to it, with tokens:

| State | Tokens | Notes |
|---|---|---|
| Rest | `Surface.*`, `Text.Secondary` or `Control.Foreground` | Quiet |
| Hover | `State.Hover`, `Control.Hover` | Answers before it is chosen; never changes size |
| Pressed | `State.Pressed`, `Control.Pressed` | |
| Focus | `State.Focus`; `State.FocusOnLit` on controls whose "on" state is already an aqua rim | See [accessibility](#14-accessibility-floor) |
| Selected | `State.Selected`, `State.SelectedSubtle`, `TrackRow.Selected` | Use a selected face where appropriate; icon-only buttons show state in the lit glyph |
| Latched or lit | `Key.*.Face`, `Key.*.Rim`, `Key.LitInk`, `Accent` | Square keys light their face; icon-only tools light their glyph |
| Disabled | `Text.Disabled` | Explain why when it isn't obvious (a tooltip or a line of text) |
| Offline or error | `State.Offline`, `State.Error`, `State.ErrorSurface`, `Track.Offline` | Always with words or a glyph |

## 11. Motion

- Motion only explains a change. Durations come from `Motion.Fast`, `Motion.Normal`, `Motion.LampRelease`, and, for
  the transport's momentary lamps, `Motion.ActionFlash` (locate lamps) and `Motion.PanicFlash` (Panic). The beat
  lamps' fade is computed, not a token: three beats at the tempo for Trail, 0.45 s for Flash
  (`MainViewModel.TransportBeatTrailBeats` and `TransportBeatFlashFade`).
- LEDs warm up and fade through `Controls/LedMotion.cs`, following the **LED fade** and **LED warm-up** settings.
- When the system asks for reduced motion, every change lands at once.
- The arrangement may auto-scroll during playback to keep the playhead in view; this is intentional. Other than that
  viewport movement, only the playhead, meters, and lights move.
- **Linux limitation:** Bluestone does not currently detect a system reduced-motion preference on Linux; the
  application LED fade and warm-up switches remain available. Cross-desktop support is tracked in
  [issue #156](https://github.com/djflan/Bluestone/issues/156).
- `StoneMark` animation belongs to the splash and About only.

## 12. Workspace regions

The window has fixed semantic regions ([ADR 0036](adr/0036-semantic-workspace-and-device-view.md)): the toolbar, the
arrangement, the inspector, the Browser, the editors and Device View, the Mixer, the transport bar (in the top bar),
and the status line, with Settings as a popover ([ADR 0051](adr/0051-settings-popover.md)). Use these names, as the
[user guide](user-guide.md) does. A new view joins a region; it doesn't invent free-floating docking.

The layout is fixed: the top bar across the window, holding the Mixer and Editors toggles and undo and redo at the
left, the consolidated transport in the middle, and the Settings gear at the right (the project's name is the window
title's, not repeated in the top bar); under it the Inspector at the
left and the Browser at the right, each `Width.SidePane` and running down to the status line; between them the
arrangement over the detail region; and the status line across the foot, holding the Inspector and Browser toggles at
its ends under the panes they show. See [spacing, density, and geometry](#6-spacing-density-and-geometry) for the
side-pane and one-row transport rules.

**The device seam ("Pip Foot", [ADR 0037](adr/0037-parallel-signal-bundle.md)).** Between two cards, in the
`DevicePanel.Gap`: a routed tap (when the point is routed on) on the cards' header midline; a narrow stereo LED ladder
in a 10 DIP well starting just under the header divider; and a round MIDI LED centered in the seam's foot, level with
the cards' footer row. The MIDI LED is always drawn: lit in the MIDI light color while notes are held, a dark lens
when none are, and an empty lens in a muted ring where notes can't pass. The insertion **+** appears only on hover or
keyboard focus, as an opaque disc over the lower end of the ladder, and moves nothing. The seam has no caption; its
tooltip and screen-reader name say what it shows. Its LED glow stays inside the seam and never lies over a card.

## 13. Copy and voice

- **US English** ("color", "center"). **Sentence case** for labels, buttons, menu items, tooltips, and screen-reader
  names.
- **A musician's words.** "Mixer meters", not "MixerGradient". Technical names appear only when they identify a real
  device, protocol, or diagnostic.
- **Units always**: dB, ms, Hz, %, bars and beats.
- **Errors say three things**: what happened, what is still safe, and what the musician can do next.
- **Shortcuts** are written "Ctrl/Cmd + ,".

## 14. Accessibility floor

- **Contrast:** text a musician reads is at least 4.5:1 against the surface it sits on. Large text (18.66 px bold or
  24 px), icons, focus rings, and borders that carry meaning are at least 3:1. Glyphs on lit key faces meet 4.5:1
  against the darkest stop of the face.
- **Focus:** every focusable control shows a ring on keyboard focus, using `State.Focus` (or `State.FocusOnLit`), at
  least 2 px and 3:1 against its neighbors, never clipped by a container (`Inset.FocusRingOutset`). Removing the default
  focus adorner requires drawing a replacement.
- **Hit targets:** at least 24×24 px. A smaller target passes only if a 24 px circle centered on it overlaps no other
  target or circle, or another control in the same view that meets 24×24 does the same thing (WCAG 2.5.8).
- **Keyboard:** every action works from the keyboard in a logical tab order; Escape closes transient UI. Custom-drawn
  controls expose their role, value, and checked state through an automation peer.
- **Screen readers:** every interactive control and every icon-only button has an `AutomationProperties.Name` in
  sentence case. Live announcements are polite and throttled, as the status line's are.
- **Reduced motion** is honored (see [motion](#11-motion)).
- **Scaling:** at 100%, 150%, and 200% display scaling and the compact window size, no text or control is clipped,
  overlaps, or becomes unreachable.

## 15. Do and don't

| Do | Don't |
|---|---|
| Light a key's face when it latches | Make idle panels, text, or borders glow |
| Cut readouts into wells | Put a readout in a floating box with a shadow |
| Keep a strip's width when its name is long; truncate with a tooltip | Let a control grow on hover or selection |
| Use `Font.Mono` for numeric readouts that change while you watch | Let digits jump in width during playback |
| Say "Keys: MIDI only, no hardware destination" | Show a fader that does nothing |
| Draw a plugin, a hardware device, and a Bluestone device in the same card | Style plugins or hardware as second-class |
| Name tokens and classes | Paste a hex value, a font name, or a pixel size |
| Use the stock `ComboBox` on a settings page | Restyle a stock control for one view |

![Current Device View playing in the workspace, with the Browser open and signal shown at each chain junction](images/identity-r6/device-chain.png)

## 16. Themes

A theme ([ADR 0053](adr/0053-themes.md)) holds values only: every color token, the three meter gradients, the MIDI
light color, the peak-marker color, the Fluent palette colors, and a **variant** (Light, Midtoned, or Dark) that
describes its overall scheme. It can't change roles,
geometry, type, or any rule in this guide.

- **Slate Studio** is the default and the only theme Bluestone ships, variant Dark: cool slate surfaces divided by
  hairlines, with a few points of light. Its shipped values are the colors in `Tokens.axaml` and the gradient and MIDI
  defaults.
- A theme is a JSON file in the settings folder (`themes/slate-studio.json`) holding only what differs from the
  shipped theme, so improvements to the shipped colors reach everything nobody changed. Settings writes it: editing a
  gradient or the MIDI light saves into the theme, and **Reset theme** puts every member back. The file is Bluestone's;
  editing it by hand is at your own risk, and a file Bluestone can't read falls back to the default theme.
- **Adding a color:** add a Color token (and its brush) to `Tokens.axaml` with a semantic name and a role in
  [section 3](#3-color-roles); read it in custom-drawn controls through `Theme/Palette.cs`. The theme picks it up
  automatically, and a UI test checks that every token brush follows its theme color. A gradient or shadow token must
  also be listed in `ThemeApplier.GradientSources` or `ThemeApplier.ShadowSources`.
- **A future Light or Midtoned theme** must keep every role readable: the contrast floor applies to every theme, and a
  role keeps its meaning (accent is still selection; red is still record and clip).

## 17. Extending

- **A token:** a semantic name (`Role.Purpose`), a place in this guide, and no duplicates of an existing role.
- **A control:** check the catalog; write its contract; build it from tokens; add it to the catalog in the same pull
  request; get Max's and Iris's review.
- **A specimen:** `DesignSpecimenTests` renders the type ramp, color roles, and controls in their states. Run it with
  `BLUESTONE_WRITE_SPECIMENS=1` to refresh the images in `docs/images/design-language/` when a control or token changes.

## 18. Known gaps

These parts of the current interface don't meet this guide yet. They are tracked in
[engineering-handoff section 7](engineering-handoff.md#7-unresolved-implementation-backlog) for a follow-up material UI
change, and new work must not copy them:

- **Contrast below the floor:** `Text.Muted` on every surface (3.1–3.9:1; 2.6:1 on `Surface.Overlay`), including the
  console's smallest captions; `Key.LitInk` on the record face's top stop (4.1:1); `State.Error` on `State.ErrorSurface`
  (3.8:1). `Track.Offline` (2.8–4.1:1) passes as an icon on panels but must not be used for text or on overlays.
- **Focus:** the default focus ring is 1 px, and on aqua-rimmed controls it is hard to see; `Shadow.Focus` is a
  different blue from `State.Focus`.
- **Plugin editor header:** its existing custom-drawn buttons are not keyboard- or screen-reader-accessible in the
  editor window ([ADR 0048](adr/0048-plugin-editor-window-header.md)); the matching device-panel controls and the
  global computer-keyboard MIDI control in the transport remain accessible.
- **Colors outside the theme:** some custom-drawn surfaces still use fixed colors (the knob cap and face, the fader
  body, the timeline, the time grid, the piano roll, and the shortcut sheet); they don't follow a theme until they move
  to tokens. The UI test that forbids raw colors lists each one.
- **Light outside the glow setting:** the armed track key glows through `Shadow.RecordGlow`, which ignores the LED
  glow setting.
- **Hit targets:** the mixer's M, S, and arm keys are 15 px with 1 px spacing.
- **Typed values:** knobs have no typed entry.
- **Motion:** style transitions use raw durations rather than `Motion.Fast` and `Motion.Normal`, and ignore reduced
  motion; only LEDs honor it.
- **Off-ramp sizes:** a few font sizes and many layout sizes in `MainWindow.axaml` and `Theme/Bluestone.axaml` are raw
  numbers rather than tokens.
- **Naming:** `Key.Accent.Face` is blue rather than the accent; the transport's loop toggle and the loop key use
  different colors; component tokens repeat values instead of referring to a base token.
- **Named colors:** code still uses `Colors.White`, `Colors.Black`, and similar named colors for shading; the raw-color
  test doesn't catch them.
- **Escape:** while the Reset theme confirmation is open, Escape closes Settings rather than the question (nothing is
  reset).
- **Spelling:** code identifiers still say "Colour" (`ColourPicker`, `LedColours`); new code says "Color".
- **Themes:** no theme picker, no live theme switching, and no Light or Midtoned theme yet.

## Glossary

- **Bed:** the surface console strips and device cards sit on.
- **Gutter:** a recessed strip that holds glyph keys or LEDs.
- **Junction:** the seam between two devices in a chain, showing the signal that passes.
- **Key:** a square or text button with a physical face that can latch and light.
- **Ladder:** an LED meter made of separate cells.
- **Lamp:** a single indicator light (clip, MIDI, note).
- **Plate:** the track-color name plate at the foot of a strip.
- **Well:** the deepest recess, holding readouts and meters.
