# 0054. F7 brand identity

- Status: Accepted
- Date: 2026-11-29

## Context

Bluestone's mark was a crystalline gem: 30 facets in a dark recess inside a luminous hexagonal shell, with a hexagram
and ridge lines. It was defined twice, once as Avalonia geometry for the still mark and icons and once as Skia code for
the animated splash. The colors were raw values scattered across the mark, the splash marble shader, and the splash
window. The README banner was a separate static image.

The maintainer approved a new identity, **F7**, from a reference image. Its direction:

- a borderless hexagonal stone of six broad facets, each with its own gradient;
- dimensionality from light and color alone;
- an animated presentation with a corona, bloom, and travelling light;
- dark, fractured obsidian behind it, with cyan and amber cracks glowing from within.

The guiding principle: move visual complexity out of the brand's geometry and into the light and the environment
round it.

## Decision

### One brand definition

The brand is defined once, in `src/dotnet/Bluestone.Desktop/Brand/`:

- **`F7Art`** holds every brand color and art parameter:
  - the palette;
  - each facet's gradient, inward edge light, and highlights;
  - the rim, emission, bloom, motion, and corona;
  - the splash marble (stone colors, strata, fracture trunks, calm areas);
  - the splash composition, its text colors, and the README lockup's text colors.

  It holds no drawing code, so the look is tuned here without architectural change.
- **`F7Mark`** is the only renderer of the mark. It draws, in gem units:
  - the stone;
  - the bloom behind it;
  - the rim over it;
  - the still mark and its PNG export.

  Perimeter styles are borderless, thin, and emissive. The other forms are monochrome and a simplified small-icon
  form; `F7Layers` turns individual light components off for review.
- **`F7Svg`** writes the same definition as SVG for the website and other vector use.

`StoneMark` (the control, icons, and Dock image), the animated splash visual, the corona, and `MarbleSlab` all read
from these. No other code defines brand colors. The raw-color lint (`RawColorLintTests`) treats `Brand/F7Art.cs` as
the brand palette and fails on new raw colors elsewhere. It cannot see SkSL or `SKColor` literals, so review keeps
those in `F7Art`, passed to the shaders as uniforms.

### The mark

- **Geometry:** six centre-to-corner triangles of a pointy-top hexagon. No shell, housing, ridge lines, hexagram, or
  permanent outline.
- **Light axis:**
  - upper left is luminous cyan with a specular highlight;
  - right and lower right are orange to amber;
  - upper right is dark steel blue and lower left near-black, across the axis.
- **Light at the perimeter** has three independently tunable parts:
  - inward edge light inside each facet, from near-white through gold to burnt amber on the warm side and cyan on the
    cool side;
  - a narrow rim in the facets' own hues, white-hot only where cyan meets amber;
  - outward bloom in near, wide, and far stages that deepen toward orange and azure.

  The corona streams off the perimeter.
- **Presentations:**
  - **borderless** is the primary mark;
  - **emissive** is used on the splash and About;
  - **thin white perimeter** is a comparison style only and is not used;
  - **monochrome** is for single-ink use.
- **Small sizes:** up to 64 px the facets are flat colors, drawn exactly on the pixel grid, with the dark facets lifted
  a little so the silhouette holds on a dark Dock.

### The animated splash

The existing architecture stays: render-thread composition visuals, a still first frame, a wake-up, and procedural
variation per launch within a fixed composition.

- The light wakes, each edge breathes on its own period, and a glint travels the perimeter. The geometry never moves.
- The marble is baked once per size on the render thread, then lit each frame. The bake has four parts:
  - a geological height field: plates meeting at chipped steps, over diagonal layering;
  - fractures traced as cracks, each a recessed channel with variable emission and a reach that lights only the faces
    turned toward it;
  - fixed calm areas behind the text;
  - fracture keep-outs round the text.
- Where a shader cannot compile or a surface cannot be created, the splash falls back to a plain card and the mark to
  its still form; neither can stop start-up.

### Reproducible review

`BrandRenderSheet` (explicit UI tests) renders, with fixed seeds and frozen times:

- every presentation and the icon sizes;
- splash seeds and wake-up timestamps;
- the ten diagnostic stages (stone height, normals, neutral light, fracture geometry, emission, fracture light, gem
  gradients, gem edge light, gem full light, composite);
- the README lockup in versions for light and dark themes.

Brand assets in the repository come from these renders, not from external tools.

## Consequences

- One edit in `F7Art` changes the mark everywhere it appears: splash, About, window and Dock icons, exports, and the
  README.
- The splash allocates about 4× less per frame than before and compiles no shader per frame. On machines without a GPU,
  the one-time marble bake delays the first splash frame (about 2.4 s at 2x); baking at reduced resolution or off the
  render thread is backlog.
- Brand colors are fixed artwork, not theme tokens ([ADR 0053](0053-themes.md)): they never follow a theme.
- Rendering is verified on macOS with Metal only. Windows (ANGLE), Linux, and non-Retina displays are not yet
  verified.
