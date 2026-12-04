# 0053. Themes

- Status: Accepted; amends 0036; theme identity and metadata amended 2026-12-04
- Date: 2026-11-27

The original decision below is retained as history. The current default color theme is **Slate Studio**, under
the **Signal & Surface** design language (ADR 0052); the
[2026-12-04 amendment](#amendment-2026-12-04-slate-studio) governs the theme name and file identity.
The [metadata amendment](#amendment-2026-12-04-stable-theme-metadata) adds descriptive fields without changing
the theme format version.

## Context

ADR 0036 defined one dark theme as tokens in `Theme/Tokens.axaml`. Its Identity R6 amendment made meter colors a
user preference: the signal gradients and the MIDI color are edited in Settings ▸ Display, saved in
`display-settings.json`, and applied through `Theme/MeterGradient`. So the look's colors live in two places with
two persistence rules, and the name "Machined" referred to the theme. ADR 0052 gives that name to the design
language, which separates the rules (the guide) from the values (a theme).

## Original decision (amended 2026-12-04)

### A theme is a JSON file

A theme holds:

- `name` and `version` (the theme format version);
- `variant`: `light`, `midtoned`, or `dark`. It describes the overall scheme and maps to Avalonia's
  `RequestedThemeVariant`: `light` to Light, `midtoned` and `dark` to Dark. Only Dark Sodalite's `dark` has been
  designed and tested;
- `colors`: every color token, keyed by its exact `Color` resource key in `Tokens.axaml` (for example
  `Surface.BaseColor`), plus the Fluent palette colors in `App.axaml` under `Fluent.*` keys;
- the three meter gradients (mixer, chain, and gain), the MIDI color, and the peak marker color (`peakMarkerColor`,
  the current-peak line inside a Peak + RMS meter's RMS fill; whether it shows is a display preference).

### One shipped theme, one source of defaults

Bluestone ships one theme, **Dark Sodalite** (variant `dark`), and it is the default. Its values are the colors in
`Tokens.axaml` and `App.axaml` plus the gradient and MIDI defaults in code (`SignalGradient.Default`,
`SignalGradient.GainDefault`, and `#3CCBF4`). There is no separate default theme file to keep in step.

### The user's copy

The user's copy is `<settings folder>/themes/dark-sodalite.json`, written on first run. It holds only the members
that differ from the shipped theme (with the name, variant, and version), so a later release's improved colors, such
as a contrast fix, reach every member the user never changed. The file is Bluestone's: Settings writes it, and
editing it by hand is unsupported and at the user's own risk.

Editing a gradient, the MIDI color, or the peak marker color in Settings ▸ Display writes into the active theme file; there is no separate
override layer. Changing a non-color display preference never writes the theme file. Every theme member has its
shipped default: each gradient's reset and the MIDI and peak marker colors' resets revert one member, and **Reset theme** (after
confirmation) reverts them all, leaving a file with no changes.

Reading is defensive rather than an invitation to edit. Comments and trailing commas are tolerated. A missing value takes its default. A value that
can't be used (an unknown key, an invalid color, gradient, or variant) takes its default, is reported in
Messages, and is dropped from the file at the next theme save. A missing file gives the defaults. A file that can't be parsed falls back to the default theme and is kept
aside under a new name. A file that can't be read or kept aside is never written over: theme edits then apply until
Bluestone closes and a warning says they weren't saved.

### Applying a theme

Colors apply at startup, before any window opens. The token `Color` resources are replaced and the token brushes
are updated in place, because styles hold those brush instances; `Palette`, for custom-drawn controls, reads the
resources, so a color in the file takes effect at the next launch. Gradients and the MIDI and peak marker colors apply live, as
before.

Live theme switching (`DynamicResource`), a theme picker, import and export, and Light or Midtoned themes are
deferred.

### Display settings

`display-settings.json` no longer stores the gradients or the MIDI color; its old keys are ignored. There is no
migration, because the owner's saved values equal the shipped defaults. The non-color display settings (level
style, LED fade, warm-up, glow, and glow strength) stay there.

This amends ADR 0036's §Design tokens (tokens remain the only place views get colors, but their values may now
come from the theme) and its Identity R6 amendment (meter colors are theme members, not a separate preference).

## Consequences

- A theme changes colors only. It cannot change geometry, type, roles, or rules; those belong to the tokens and
  the design language (ADR 0052).
- Colors hard-coded outside the tokens, listed in the design guide's Known gaps, do not follow the theme until
  they are moved into tokens.
- A test keeps every token brush following its color, so a brush that stops tracking its `Color` resource fails
  the build rather than ignoring the theme.
- A user with custom gradients from an earlier build loses them once; they are set again in Settings ▸ Display.
- Adding a theme later is a data file plus a picker, not a format change; switching without a restart needs
  `DynamicResource` throughout and is its own decision.

## Amendment (2026-12-04): Slate Studio

The owner approved **Slate Studio** as the name of the one shipped default color theme (variant `dark`),
replacing **Dark Sodalite**. The name supports Bluestone's professional studio/environment framing, rather than
presenting Bluestone as one instrument. The design language is **Signal & Surface** (ADR 0052): its rules are
separate from the theme's color values.

The user's copy is now `<settings folder>/themes/slate-studio.json`, with **Slate Studio** as its `name`.
There is deliberately no migration or compatibility lookup for `themes/dark-sodalite.json`: the old file is not
read or carried forward. The owner explicitly accepts this single-user break; custom values stored only in the
old file are not restored and must be set again in Settings ▸ Display. Without the new file, the shipped defaults
apply under the existing missing-file behavior.

This amendment changes only the theme name and file identity. It does not change palette values, the JSON
format or version, sparse overrides, reset behavior, or when colors apply. It adds no theme or picker, and it
does not change control behavior or the separation between language rules and theme values. The earlier
no-migration decision for color keys in `display-settings.json` remains separate and unchanged.

## Amendment (2026-12-04): Stable theme metadata

The default theme carries stable string metadata alongside its `name`:

- `description`: `Dark slate surfaces and vivid signal accents for a professional studio workspace.`
  Describes Slate Studio's visual character within the **Signal & Surface** design language.
- `author`: `Dan Flanigan`. Credits the theme's author, not the user changing colors or the Settings code
  writing the file.

These are shipped theme metadata, not editable Settings preferences or sparse color overrides.
`Bluestone.Presentation` owns their definition and persistence through `ThemeDefinition` and `ThemeStore`;
Desktop continues to own applying the theme's visual values. The generated user copy at
`<settings folder>/themes/slate-studio.json` includes `name`, `description`, and `author` on creation and
subsequent saves, including after **Reset theme**, even when there are no color overrides. Missing metadata
uses the shipped metadata; it does not change color fallback or rendering. There is no metadata editor in
Settings, and hand editing remains unsupported.

The existing JSON `about` member remains separate: it is the Settings-generated warning about hand editing
and fallback behavior, not the theme description or author credit. It is not replaced by `description`.

Retain theme format `version: 1`. The original decision defines `version` as the theme format version but
does not prescribe an increment for every additive field. These descriptive fields do not change the
interpretation of existing color values, sparse overrides, or reset behavior; the existing reader ignores
unrecognized top-level metadata and uses shipped defaults when it is absent. This is an additive metadata
extension, not a new theme format or a theme-content revision counter. It does not promise that older writers
preserve the added fields, nor establish a general compatibility rule for future format changes.

This amendment leaves the Slate Studio name and file identity, palette values, and application timing
unchanged. In particular, the owner-approved decision not to read or migrate `themes/dark-sodalite.json`
still applies; adding metadata does not introduce a compatibility lookup or migration.
