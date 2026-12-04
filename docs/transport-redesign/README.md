# Adaptive top transport: continuation handoff

## Status and how to resume

**Update (2026-11-30): implemented** on `team/adaptive-top-transport-resume`; the user approved the running app.
The rest of this file is the original paused handoff, kept as the record of the approved direction
and constraints. Where it disagrees with the build, the build and these documents are current:
[ADR 0036's 2026-11-30 note](../adr/0036-semantic-workspace-and-device-view.md), the
[design language](../design-language.md) (section 6, "One-row transport in the top bar"), the
[user guide](../user-guide.md#the-window), and
[engineering handoff section 7](../engineering-handoff.md#7-unresolved-implementation-backlog), item 18, which lists
what is deferred. At the user's request the build departs from the constraints below in these ways:

- Every transport control is an unframed lamp (no frame, fill, or outline), not the reference's framed keys.
- The keyboard lamp no longer shows the octave. Loop, count-in (1 to 16 bars), and keyboard settings open from a
  right-click (or Shift+F10 or menu key) popover on each lamp, which replaces the "visible keyboard-octave readout"
  constraint below.
- The loop-range readout is sized to its text and does not shrink, so a long range widens the transport; it changes
  only when the loop is edited.
- Go to start sits next to Play; Panic is a warning-triangle lamp at the unit's right end; the MIDI input lamp is
  amber.
- Beat lamps fade smoothly, as Settings ▸ Display ▸ **Beat lamps** chooses: Trail (the default) or Flash.
- The project's name is no longer repeated in the top bar; the window title carries it.

The "What is saved in code" and "Remaining implementation and validation" sections below describe the paused
snapshot, not the current code.

The original handoff follows.

At the time this handoff was written, this was a paused, **unfinished and unvalidated** `/team build`, not a finished
feature or PR-ready change. The user had approved the rendered design direction, but not a running-app implementation.
Work was paused while a separate device-chain/UI branch was still underway.

All references needed to resume are in this branch; the previous conversation and its machine-local session files
are not required.

On another computer, clone the repository, fetch, and create a continuation branch from the saved branch:

```sh
git fetch origin
git switch -c team/adaptive-top-transport-resume origin/team/adaptive-top-transport
git rebase origin/main
```

Wait for the other UI work to land before resuming implementation. Fetch immediately before rebasing so main is
current. If the continuation branch already exists, inspect its status before switching or rebasing it.
Resolve overlaps against the latest main, preserving its UI behavior and the approved transport intent; do not
blindly take either side. A new unpublished continuation branch can be rebased without force-pushing the saved
branch. Keep `team/adaptive-top-transport` as the original handoff snapshot.
No merge to main or CI run is needed merely to retrieve this handoff.

Start with the approved reference below, then inspect the diff from the latest main.
Finish implementation and validation, show normal and compact running-app screenshots to the user for final
approval, and only then run the repository's [PR-readiness workflow](../../.github/skills/pr-readiness/SKILL.md)
and open a PR.

## Approved references

- [Approved adaptive stress-test screenshot](approved-adaptive.png): the final approved direction.
- [Adaptive stress-test HTML](transport-stress-r5.html): **card 03, "Adaptive: grows only for the meter, smaller
  font for extremes."** Cards 01 and 02 are comparisons, not the selected implementation.
- [Round 5 HTML](transport-mockups-r5.html): **concept 03, "All lamps"**, showing stopped, playing, count-in,
  and recording states. The adaptive stress-test sizing supersedes this earlier concept's counter widths.

Open either HTML file in a browser from this checkout. Font URLs are repository-relative and use the already
committed JetBrains Mono fonts; no Node packages, previous computer paths, or network assets are required.
The screenshot preserves the exact appearance the user approved even if platform UI fonts differ.
These are static visual mockups, not working transport controls or proof of app behavior.
The stress page exposes `window.__verdicts` and `window.__overflow` for inspection in browser developer tools.
Mockup CSS freezes the reference palette; production code must use the current theme tokens by key, not copy
the mockup's raw values.

Packaging checks on 2026-11-29: both HTML pages opened offline in Chromium with both font faces loaded and no
page/asset errors; all handoff links resolved; the approved image matched its original SHA-256.
The adaptive card's 14 rows had zero clipped elements and zero top-bar overflow, reproducing the historical
width bands below. These checks validate the portable references only, not the unfinished app code.

![Approved adaptive transport](approved-adaptive.png)

## User decisions and hard constraints

The transport is too cluttered and takes too much space. Move it to the **top bar** as one consolidated unit,
inspired by the consolidated-display workflow of other DAWs while retaining Bluestone's "Signal & Surface" visual
language (then named "Machined & Precision Milled").

The user rejected the early designs because they did not consolidate enough, omitted playhead controls, and
left metronome and computer-keyboard MIDI as separate buttons. The final selection replaces raised inner
buttons with clickable illuminated icon lamps.

- Exactly **one horizontal row**. Never wrap the transport into two rows.
- Controls stay present. Do not bring back disappearing controls or a "More" overflow flyout.
- Play changes to Stop **in the same target** while playing, recording, or counting in.
- Record is a lamp that glows red during count-in and recording.
- Include permanent locate lamps: go to start, back one bar, forward one bar. Momentary actions illuminate on
  hover/press; mode lamps remain lit while enabled. Preserve focus-visible feedback too.
- Consolidate Loop, metronome, Pre/count-in, and computer keyboard as small illuminated icons within the unit.
  MIDI input activity is a status-only indicator, not a clickable mode.
- Preserve the visible loop-range and keyboard-octave readouts.
- Preserve loop editing and the full keyboard readout/settings (including channel and velocity) through a clear,
  keyboard-reachable interaction. Compact presentation is not permission to remove those behaviors.
- Count-in is red: position/beat indication and the active Pre/Record treatment, not an unrelated generic LED.
- At minimum width, elapsed time may leave the row but must remain available in a tooltip; count-in must still
  be recognizable from the red position and beat indication.
- Use current theme and `Font.*` tokens. Do not introduce a font preference or unrelated design changes.

The final sizing request was:

> I would only extend the width if we needed it (up to 16 beats). Would also be nice if the beat segments elongated
> or shortened to the box width there. Finally for exteme text values we should probably fall-back to a smaller font.

The user then said "yes approved."

## Adaptive sizing acceptance

These are the approved mockup's counter-box widths, not the width of the whole transport:

| Meter numerator | Normal layout (1440 window) | Compact layout (1040 window) |
| --- | ---: | ---: |
| 1-8 beats | 170 px | 110 px |
| 9-12 beats | 188 px | 128 px |
| 13-16 beats | 188 px | 150 px |

Beat segments share the available inner width and stretch or shorten with the box. They must not remain a fixed
four-beat strip or overflow at 16 beats. Width varies with meter/layout, **not** the current beat, number length,
play/stop state, enabled modes, or keyboard state.

Extreme text shrinks within its box instead of widening the transport or clipping. The reference fits time first,
then position/time, with illustrative floors of 11 px for position, 9.5 px for elapsed time, and 10 px for tempo.
These are mockup fitting parameters, not new hardcoded production typography tokens. Its dotted amber underlines
are diagnostic highlights of shrunk text, not requested app decoration.

The seven stress cases are reproduced in the HTML at both 1440 and 1040:

1. Typical: `5.3.240`, `0:09.480`, `120.0`, `4/4`, loop `5-9`, Keys `C3`.
2. Long session: `248.2.120`, `9:52.480`, `174.0`, `4/4`, loop `241-249`, Keys `C-2`.
3. Odd meter: `72.11.455`, `3:14.062`, `92.5`, `15/16`, loop `65-73`, Keys `C8`.
4. Extreme: `999.12.959`, `125:43.250`, `300.0`, `12/8`, loop `993-1001`, Keys `C-2`.
5. Four-digit bar: `1024.3.480`, `34:08.000`, `120.0`, `4/4`, loop `1017-1025`.
6. Sixteen beats: `132.16.880`, `4:51.770`, `140.0`, `16/16`, loop `129-137`.
7. Extreme count-in: `998.7.000`, `125:41.500`, `300.0`, `12/8`, loop `993-1001`, Keys `C-2`.

Also verify values such as `999:59.999` and loop `1000-1008` in the actual app.
The original mockup probe reported zero clipped elements and stable width within each meter band:
whole-unit widths were 622/640 px at 1440 and 562/580/602 px at 1040.
Those are historical **HTML** measurements, not a validated production layout or timing claim.
Test actual bounds, non-overlap, and text fitting in the built app rather than treating those totals as sufficient.

## What is saved in code

Snapshot commit `9d46d2f` was made from main `7ef8b9b` and contains only these four files:

- [MainViewModel.cs](../../src/dotnet/Bluestone.Presentation/MainViewModel.cs): adds `TransportBeatCount`,
  `TransportCurrentBeat`, and a read-only observable `TransportBeatSegments` collection. `OnFrame()` derives
  meter/beat from the playhead. Individual segments notify when `IsCurrent` changes.
- [MainViewModelTests.cs](../../src/dotnet/Bluestone.Tests.Unit/Presentation/MainViewModelTests.cs): adds beat
  and active-meter assertions, including segment/property notifications.
- [MainWindow.axaml.cs](../../src/dotnet/Bluestone.Desktop/Views/MainWindow.axaml.cs): removes the old
  `AttachTransportOverflow`/`FitTransport` machinery and its pane-collapse behavior. Old More event handlers
  still exist and need to be reconciled with the final markup.
- [WorkspaceShowcaseTests.cs](../../src/dotnet/Bluestone.Tests.Ui/WorkspaceShowcaseTests.cs): removes old
  footer/More layout tests and changes resize/keyboard assumptions.

**No top-bar XAML or theme/control implementation was completed.** The old transport markup remains.
Removing overflow code and tests is not, by itself, a working redesign. Restore or replace the lost assertions
with tests for the new layout; do not interpret fewer tests or an unfinished partial build as acceptance.
No verified production build/test gate results are recorded for this snapshot. Rerun validation after completing
and integrating it.

The earlier staffing plan used Lucas for integration, Max for visual markup/controls, Mike for presentation and
code-behind, Theo for ADR advice, and Caroline for accessibility. Resume with the smallest necessary team and
disjoint file ownership; do not have agents recursively delegate or edit the same files concurrently.
No final accessibility review or running-app screenshots were completed.

## Remaining implementation and validation

1. Integrate the other UI branch after it lands. Inspect current top-bar and workspace structure before editing.
2. Move the transport from the center-column footer into the top bar in
   [MainWindow.axaml](../../src/dotnet/Bluestone.Desktop/Views/MainWindow.axaml).
   Preserve the new top-bar identity, workspace, menus, settings, and other UI behavior.
3. Implement the unified lamp controls, adaptive counter and stretched segments, and measured text fitting.
   Wire existing transport/seek commands rather than altering the engine. Existing `PlayPauseCommand` stops
   playback while rolling; `StopCommand` while stopped seeks to the beginning. Preserve return-to-start through
   the dedicated locate lamp.
4. Complete code-behind cleanup and preserve editing commits, keyboard shortcuts, popup focus return, enabled
   state, toggle state, automation names, and reachability. Use semantic buttons/toggles for interactive lamps,
   not decorative indicators with pointer handlers only.
5. Add focused tests that fail without the redesign: top-bar placement, one-row fit at 1040 with side panes
   open/closed, unchanged control presence across transport/mode states, adaptive beat widths through 16,
   large-value fitting, editing/focus, and keyboard accessibility. Reconcile
   [TransportFadeTests.cs](../../src/dotnet/Bluestone.Tests.Ui/TransportFadeTests.cs) and
   [SettingsTests.cs](../../src/dotnet/Bluestone.Tests.Ui/SettingsTests.cs), which assume separate Stop/Play or
   a footer transport.
6. Inspect the running app at 1040 and 1440, including stopped, playing, count-in, recording, extreme values,
   and keyboard on/off. Isolate settings/layout writes: closing the app calls `SaveLayout()` and can save both
   workspace defaults and per-project layout. Headless screenshots supplement but do not replace running-app
   inspection.
7. Show the final screenshots beside the approved reference and **stop for the user's final approval** before
   opening/updating a PR. Directional approval was granted only for the mockup.

Use the current [contribution rules](../../CONTRIBUTING.md), [build/test ADR](../adr/0002-build-and-test-conventions.md),
and [PR-readiness gates](../../.github/skills/pr-readiness/SKILL.md). Focused examples, from repository root:

```sh
dotnet test --project src/dotnet/Bluestone.Tests.Unit/Bluestone.Tests.Unit.csproj -- --filter-class "*MainViewModelTests"
dotnet test --project src/dotnet/Bluestone.Tests.Ui/Bluestone.Tests.Ui.csproj -- --filter-class "*WorkspaceShowcaseTests"
```

Tests use Microsoft Testing Platform/xUnit v3; VSTest `--filter` can run zero tests.
Behavioral .NET changes require the applicable Release build, formatting, unit, integration, and UI gates once
implementation stabilizes. These commands are continuation instructions, not claimed passing results.
Do not run CI merely for this handoff; follow the current repository policy if CI is later needed.

## Documentation and deferred scope

Theo recommended updating the existing [ADR 0036](../adr/0036-semantic-workspace-and-device-view.md) with a dated
supersession note for transport placement instead of introducing another ADR: the workspace ownership and
transport contract do not otherwise change.
After implementing, update the footer/More descriptions in [design language](../design-language.md) sections 6
and 12 and [architecture](../architecture.md), and replace the stale "top-bar transport undecided" item in
[engineering handoff](../engineering-handoff.md) section 7.

Support beyond 16 beats and text beyond four-digit bars is deferred, not a new restriction on the underlying
musical model. Record remaining presentation limits in engineering handoff section 7 and the eventual PR's
limitations; do not silently clamp or corrupt project values.
Broad cross-platform visual checks and physical MIDI/audio/timing probes were outside this build option.
No hardware or engine-timing behavior is claimed verified.
