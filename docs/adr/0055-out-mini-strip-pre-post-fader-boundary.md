# 0055. The Device View Out marks the pre-/post-fader boundary

- Status: Accepted
- Accepted by: project owner
- Date: 2026-11-29

## Context

ADR 0037 defines the Device View seams as the chain's junctions, including its final chain-output
junction. ADR 0050 defines the next stage for an audio-capable track: the chain output enters its
track-owned mixer strip, which applies the strip controls and produces the post-fader signal. The
Master chain similarly feeds the project-owned Master strip.

The approved Out mini-strip clarifies this transition in the Device View. It must remain a view of
the existing chain-to-strip boundary, not imply that the Out is another device or a freely movable
processing point. This ADR records the presentation and ownership contract; it does not claim that
the mini-strip is implemented.

## Decision

- The full seam immediately before Out represents the final chain junction: the chain output before
  the owning mixer strip's fader.
- The Out mini-strip represents the post-fader channel output by linking to the existing mixer-strip
  state of the chain's owner. An arrangement track uses its track-owned strip; the Master chain uses
  the project-owned Master strip.
- Out is a boundary concept in the Device View. It does not add a movable chain node, another
  routing junction, a new strip owner, or separately persisted state. Any controls it presents
  reflect or edit the existing owning strip state.
- If a chain has no corresponding audio mixer strip, including a rack chain or a MIDI-only chain,
  retain the existing chain-meter fallback rather than inventing mixer-strip state. The Master chain
  is not such an exception; it uses the Master strip.
- Nested effect chains with their own pre-fader and post-fader sections remain a future direction.
  They are not part of this decision or the current chain contract; their ownership and signal-flow
  semantics require a separate design when that work is taken up.

## Consequences

- The Device View distinguishes the signal at the end of the device chain from the signal after the
  track or Master fader, without creating a second source of mixer state.
- The Out representation must follow the same strip owner as the Mixer and must not be presented as
  an arbitrary insertion, movement, or routing point.
- The Master chain opens in a Device View (from a Master insert). Its Out binds the shared Master strip through
  `OutMasterStrip`, separate from a track's `OutStrip`, and has no output picker: the Master goes to the project's
  audio out.
- Chain-meter fallback behavior remains available where there is no mixer strip. This decision does
  not change project persistence, routing, audio processing, or device-chain ownership.
