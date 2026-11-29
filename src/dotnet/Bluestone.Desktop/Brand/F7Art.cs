using SkiaSharp;

namespace Bluestone.Desktop.Brand;

/// <summary>
/// The F7 mark's art direction in one place: palette, the six facets' gradients, perimeter light, bloom, and motion. The
/// renderer (<see cref="F7Mark"/>) only reads these, so the look is tuned here without touching how it is drawn.
/// <para>
/// Geometry is in gem units: the centre is (0, 0), the six corners are at radius 1 (pointy top, y down), so a value here
/// keeps its meaning at any size. Corner k sits at -90° + 60°·k: 0 top, 1 upper right, 2 lower right, 3 bottom, 4 lower
/// left, 5 upper left. Facet k and outer edge k run from corner k to corner k + 1.
/// </para>
/// </summary>
internal static class F7Art
{
    /// <summary>The gem's corner radius in the 100-unit design box. The rest of the box is room for bloom and corona.</summary>
    public const float Radius = 47;

    /// <summary>The palette the facets, light, and marble are drawn from. Brand colors: they never follow a theme.</summary>
    public static class Palette
    {
        public static readonly SKColor Obsidian = SKColor.Parse("#020910");
        public static readonly SKColor Midnight = SKColor.Parse("#0B2D44");
        public static readonly SKColor Sapphire = SKColor.Parse("#00669C");
        public static readonly SKColor Azure = SKColor.Parse("#00C8F2");
        public static readonly SKColor Cyan = SKColor.Parse("#65EDFF");
        public static readonly SKColor BurntAmber = SKColor.Parse("#A94C09");
        public static readonly SKColor Orange = SKColor.Parse("#FF8108");
        public static readonly SKColor Gold = SKColor.Parse("#FFB52E");
        public static readonly SKColor WhiteHot = SKColors.White;

        /// <summary>The base under the facets, where their seams meet.</summary>
        public static readonly SKColor Shadow = SKColor.Parse("#010507");

        /// <summary>The cyan the specular's halo whitens toward, and the warm travelling light.</summary>
        public static readonly SKColor SpecularHalo = SKColor.Parse("#9FFDFE");
        public static readonly SKColor WarmGlint = SKColor.Parse("#FFE27A");
    }

    /// <summary>A gradient stop: a color and where it falls (0 at the start, 1 at the end).</summary>
    public readonly record struct Stop(SKColor Color, float At);

    /// <summary>
    /// A soft spot of light on a facet, in gem units: an ellipse <paramref name="Radius"/> long and
    /// <paramref name="Radius"/> × <paramref name="Squash"/> across, turned <paramref name="Degrees"/>, at
    /// <paramref name="Strength"/>. Hot spots add light (the specular); sheens screen it (a soft lift on dark faces).
    /// </summary>
    public readonly record struct Spot(SKPoint At, float Radius, SKColor Color, float Strength, float Squash = 1, float Degrees = 0, bool Hot = false);

    /// <summary>
    /// Light inside a facet along its outer edge, as if the crystal conducted and scattered it: the <paramref name="Ramp"/>
    /// runs from the edge (0) inward to <paramref name="Width"/> (1, gem units), and the light is as strong as
    /// <paramref name="FromStrength"/> at the edge's first corner and <paramref name="ToStrength"/> at its second. This
    /// inward falloff is tuned apart from the rim (<see cref="Rim"/>) and the outward bloom (<see cref="Bloom"/>).
    /// </summary>
    public sealed record Band(Stop[] Ramp, float Width, float FromStrength, float ToStrength);

    /// <summary>
    /// One facet: a linear gradient from <c>From</c> to <c>To</c> (gem units, measured from the reference), the light along
    /// its outer edge, soft spots of light, and the single color used at icon sizes (the dark facets lifted a little there,
    /// so the silhouette holds on a dark Dock or taskbar).
    /// </summary>
    public sealed record Facet(string Name, SKPoint From, SKPoint To, Stop[] Stops, Band? Band, Spot[] Spots, SKColor Flat);

    /// <summary>
    /// The six facets, clockwise from the top (facet k spans corners k and k + 1). Gradients, bands, and spots are measured
    /// from the approved reference (Iris's F7 spec): the light axis runs from the upper left (cyan) to the lower right
    /// (amber); the dark pair (upper right and lower left) sits across it.
    /// </summary>
    public static readonly Facet[] Facets =
    [
        // Upper right: dark steel blue, a little lighter toward the top, with a warm-grey sheen where cyan meets amber.
        new("upper-right", Along(-0.36f, -0.93f, 0.10f), Along(-0.36f, -0.93f, 0.75f),
            [new(SKColor.Parse("#013A5A"), 0), new(SKColor.Parse("#013656"), 0.33f), new(SKColor.Parse("#013C63"), 0.66f), new(SKColor.Parse("#014E80"), 1)],
            new([new(Rgba("#1E8FD8", 0.9f), 0), new(Rgba("#016DB7", 0.5f), 0.35f), new(Rgba("#013C63", 0), 1)], 0.1f, 1, 0),
            [new(new(0.76f, -0.47f), 0.18f, SKColor.Parse("#4D443F"), 0.6f)],
            SKColor.Parse("#0B4F7A")),

        // Right: a vertical ramp from orange to hot yellow, fully saturated.
        new("right", new(0, -0.5f), new(0, 0.5f),
            [new(SKColor.Parse("#F26400"), 0), new(SKColor.Parse("#FE8000"), 0.33f), new(SKColor.Parse("#FE9700"), 0.5f), new(SKColor.Parse("#FEC601"), 0.67f), new(SKColor.Parse("#FFF40A"), 1)],
            new([new(Rgba("#FFF8D0", 0.95f), 0), new(Rgba("#FFD84A", 0.85f), 0.14f), new(Rgba("#FFA514", 0.55f), 0.4f), new(Rgba("#FF7A00", 0.22f), 0.7f), new(Rgba("#E25A00", 0), 1)], 0.3f, 0.55f, 1),
            [],
            SKColor.Parse("#FE9700")),

        // Lower right: burnt orange in the centre's shadow, rising to yellow along its outer edge.
        new("lower-right", Along(0.78f, 0.63f, 0.17f), Along(0.78f, 0.63f, 0.85f),
            [new(SKColor.Parse("#742F00"), 0), new(SKColor.Parse("#AB4400"), 0.33f), new(SKColor.Parse("#FC6F01"), 0.66f), new(SKColor.Parse("#FFBD01"), 1)],
            new([new(Rgba("#FFF6C0", 1), 0), new(Rgba("#FFCE2E", 0.9f), 0.14f), new(Rgba("#FF9A0C", 0.65f), 0.38f), new(Rgba("#E86A00", 0.3f), 0.65f), new(Rgba("#A84400", 0), 1)], 0.34f, 1, 0.5f),
            [],
            SKColor.Parse("#DE5C00")),

        // Lower left: nearly black, a sapphire band along its edge and a neutral sheen at the bottom corner.
        new("lower-left", Along(-0.29f, 0.96f, 0.18f), Along(-0.29f, 0.96f, 0.84f),
            [new(SKColor.Parse("#010508"), 0), new(SKColor.Parse("#02090E"), 0.33f), new(SKColor.Parse("#011727"), 0.66f), new(SKColor.Parse("#163447"), 1)],
            new([new(Rgba("#0A6FA8", 0.85f), 0), new(Rgba("#075582", 0.45f), 0.35f), new(Rgba("#02131F", 0), 1)], 0.09f, 0.9f, 0.9f),
            [new(new(-0.05f, 0.92f), 0.15f, SKColor.Parse("#4D4A4D"), 0.6f)],
            SKColor.Parse("#04253A")),

        // Left: navy rising to azure at its outer edge, strongest toward the upper-left corner.
        new("left", Along(-0.92f, -0.38f, 0.17f), Along(-0.92f, -0.38f, 0.85f),
            [new(SKColor.Parse("#001C2E"), 0), new(SKColor.Parse("#012A44"), 0.33f), new(SKColor.Parse("#014573"), 0.66f), new(SKColor.Parse("#0080CE"), 1)],
            new([new(Rgba("#C8FCFF", 0.85f), 0), new(Rgba("#40E2FF", 0.75f), 0.14f), new(Rgba("#0A9FEA", 0.5f), 0.42f), new(Rgba("#05507F", 0.2f), 0.72f), new(Rgba("#012A44", 0), 1)], 0.28f, 0.45f, 1),
            [new(new(-0.82f, -0.42f), 0.12f, SKColor.Parse("#00B3FE"), 0.8f)],
            SKColor.Parse("#0A4470")),

        // Upper left, the hero face: sapphire at the centre saturating to electric cyan, with the stone's specular.
        new("upper-left", Along(-0.88f, -0.48f, 0.16f), Along(-0.88f, -0.48f, 0.84f),
            [new(SKColor.Parse("#007AC3"), 0), new(SKColor.Parse("#00BAFE"), 0.33f), new(SKColor.Parse("#32FDFE"), 0.66f), new(SKColor.Parse("#34FDFE"), 1)],
            new([new(Rgba("#E8FFFF", 0.7f), 0), new(Rgba("#76FCFD", 0.55f), 0.18f), new(Rgba("#19C6FF", 0.25f), 0.5f), new(Rgba("#00BAFE", 0), 1)], 0.24f, 0.7f, 0.5f),
            [new(new(-0.44f, -0.51f), 0.22f, SKColors.White, 1, 0.45f, -30, Hot: true)],
            SKColor.Parse("#00F5FE")),
    ];

    /// <summary>
    /// The rim: light caught right at the stone's boundary, along each outer edge from its first corner to its second
    /// (alpha is how strongly). It follows the hue of the light beside it and runs white-hot only where cyan meets amber,
    /// so it reads as light, never as a frame.
    /// </summary>
    public static readonly Stop[][] Rim =
    [
        [new(Rgba("#3DFBFE", 0.9f), 0), new(Rgba("#C2F9FD", 0.9f), 0.5f), new(Rgba("#E8F4FD", 1), 0.65f), new(Rgba("#FEF4D8", 0.95f), 0.8f), new(Rgba("#FDD875", 0.85f), 1)],
        [new(Rgba("#FDD875", 0.85f), 0), new(Rgba("#FEF95A", 0.95f), 0.5f), new(Rgba("#FDFB60", 0.95f), 0.8f), new(Rgba("#FEFEAC", 1), 1)],
        [new(Rgba("#FEFEAC", 1), 0), new(Rgba("#FEFD6B", 0.95f), 0.65f), new(Rgba("#FFFC9C", 0.95f), 1)],
        [new(Rgba("#FFFC9C", 0.95f), 0), new(Rgba("#FEF4D8", 1), 0.06f), new(Rgba("#E8F4FD", 1), 0.2f), new(Rgba("#6EFEFE", 0.85f), 0.5f), new(Rgba("#08F3FB", 0.75f), 1)],
        [new(Rgba("#08F3FB", 0.75f), 0), new(Rgba("#1AFEFE", 0.85f), 0.5f), new(Rgba("#4EFFFF", 0.9f), 1)],
        [new(Rgba("#4EFFFF", 0.9f), 0), new(Rgba("#BFFDFD", 0.95f), 0.35f), new(Rgba("#E5FDFD", 1), 0.65f), new(Rgba("#3DFBFE", 0.9f), 1)],
    ];

    /// <summary>
    /// The rim of a still mark with no bloom round it (icons, exports): each edge in its facet's own hue and no white-hot
    /// crossovers, faint on the dark facets' edges, so without a glow to explain it the rim never reads as a frame.
    /// </summary>
    public static readonly Stop[][] StillRim =
    [
        [new(Rgba("#1A8FD8", 0.35f), 0), new(Rgba("#0A6FB0", 0.3f), 1)],
        [new(Rgba("#FFA020", 0.8f), 0), new(Rgba("#FFE040", 0.85f), 1)],
        [new(Rgba("#FFE040", 0.85f), 0), new(Rgba("#FFB020", 0.7f), 1)],
        [new(Rgba("#0A5A8A", 0.3f), 0), new(Rgba("#1A8FD8", 0.35f), 1)],
        [new(Rgba("#14B8F0", 0.6f), 0), new(Rgba("#4AEFFF", 0.8f), 1)],
        [new(Rgba("#4AEFFF", 0.8f), 0), new(Rgba("#30D8FF", 0.7f), 1)],
    ];

    /// <summary>
    /// The light the stone gives off, by direction from its centre in screen degrees (0 right, 90 down): cyan round the
    /// left, amber round the right, falling to a dim, greyed light at the two crossovers. Alpha is how strongly.
    /// </summary>
    public static readonly (float Degrees, SKColor Color)[] EmissionNear =
    [
        (0, Rgba("#FEBE10", 1)),
        (60, Rgba("#FE8C13", 1)),
        (90, Rgba("#C68652", 0.42f)),
        (120, Rgba("#29E0FE", 1)),
        (180, Rgba("#00E0FE", 1)),
        (240, Rgba("#18FCFE", 1)),
        (270, Rgba("#02AFFB", 1)),
        (300, Rgba("#5CC5FB", 0.6f)),
        (314, Rgba("#8C6A55", 0.35f)),
        (330, Rgba("#D96F35", 0.45f)),
        (360, Rgba("#FEBE10", 1)),
    ];

    /// <summary>
    /// The same light further out: as it falls off it deepens, amber toward orange and burnt orange, cyan toward azure and
    /// sapphire (measured: cyan G/B 1.0 → 0.6, amber G/R 0.75 → 0.4), so the bloom never turns olive or teal.
    /// </summary>
    public static readonly (float Degrees, SKColor Color)[] EmissionWide =
    [
        (0, Rgba("#FE7C07", 1)),
        (60, Rgba("#FE9917", 1)),
        (90, Rgba("#9A6A4A", 0.42f)),
        (120, Rgba("#0096F0", 1)),
        (180, Rgba("#0096F0", 1)),
        (240, Rgba("#00A6F8", 1)),
        (270, Rgba("#0090E8", 1)),
        (300, Rgba("#3A8FD0", 0.6f)),
        (314, Rgba("#8C6A55", 0.35f)),
        (330, Rgba("#C0602A", 0.45f)),
        (360, Rgba("#FE7C07", 1)),
    ];

    public static readonly (float Degrees, SKColor Color)[] EmissionFar =
    [
        (0, Rgba("#B84A04", 1)),
        (60, Rgba("#A84400", 1)),
        (90, Rgba("#5A4A40", 0.4f)),
        (120, Rgba("#0062B0", 1)),
        (180, Rgba("#0062B0", 1)),
        (240, Rgba("#005A9E", 1)),
        (270, Rgba("#0070C0", 1)),
        (300, Rgba("#2A5A88", 0.6f)),
        (314, Rgba("#5A4A40", 0.35f)),
        (330, Rgba("#8A3A10", 0.45f)),
        (360, Rgba("#B84A04", 1)),
    ];

    /// <summary>How each edge's light is weighted in the corona, clockwise from the top-right edge: the crossovers are dim.</summary>
    public static readonly float[] EdgeStrength = [0.55f, 1, 1, 0.6f, 1, 1];

    /// <summary>
    /// The bloom round the stone onto whatever is behind it, measured as two stages: a near halo hugging the perimeter
    /// and a wide bloom. Blurs (Gaussian sigma) and widths in gem units.
    /// </summary>
    public static class Bloom
    {
        public const float FarBlur = 0.5f;
        public const float FarStrength = 0.9f;
        public const float WideBlur = 0.15f;
        public const float WideStrength = 1f;

        /// <summary>How far the wide bloom's source reaches past the perimeter, as a scale of the stone, to carry its light outward.</summary>
        public const float WideSpread = 1.05f;
        public const float NearBlur = 0.045f;
        public const float NearWidth = 0.07f;
        public const float NearStrength = 1f;

        /// <summary>The rim: its width at the boundary and the slight blur that keeps it light rather than a stroke.</summary>
        public const float RimWidth = 0.026f;
        public const float StillRimWidth = 0.018f;
        public const float RimBlur = 0.008f;
    }

    /// <summary>How the light moves on the splash. Times in seconds.</summary>
    public static class Motion
    {
        /// <summary>How long the light takes to come alive after the mark first appears.</summary>
        public const double WakeSeconds = 1.1;

        /// <summary>How bright the edges are on the first frame, before waking (a fraction of full).</summary>
        public const float AsleepEdge = 0.6f;

        /// <summary>How far each edge's light breathes either way, as a fraction, and over what periods.</summary>
        public const float Breath = 0.16f;

        public static readonly double[] BreathPeriods = [7.3, 9.1, 8.2, 11.7, 6.9, 10.3];

        /// <summary>The travelling light: how long one lap of the perimeter takes, and how strong it is.</summary>
        public const double GlintLapSeconds = 14;

        public const float GlintStrength = 0.55f;

        /// <summary>How far along the perimeter the travelling light spreads, in edges.</summary>
        public const float GlintSpread = 0.45f;

        /// <summary>The radius of the travelling light on the facets, in gem units.</summary>
        public const float GlintRadius = 0.38f;
    }

    /// <summary>The corona: how far it reaches past the perimeter (gem units) and how strong it is at full light.</summary>
    public static class Corona
    {
        public const float Reach = 0.72f;
        public const float Strength = 1f;
    }

    /// <summary>At or below this size in pixels the mark drops its gradients' finer stops and highlights.</summary>
    public const int SmallPixels = 32;

    /// <summary>
    /// The splash composition: where the stone sits on the slab and how large, as fractions of the slab (x of its width,
    /// y and radius of its height), measured from the reference.
    /// </summary>
    public static class Splash
    {
        public const float GemX = 0.175f;
        public const float GemY = 0.428f;
        public const float GemRadius = 0.237f;

        /// <summary>About keeps the composition a little smaller and higher, clear of its small print.</summary>
        public const float AboutGemY = 92f / 268;
        public const float AboutGemScale = 0.82f;

        /// <summary>The splash's text, measured from the reference: the status, its detail, the version, and PRE-RELEASE.</summary>
        public static readonly SKColor Status = SKColor.Parse("#FAFAFA");
        public static readonly SKColor Detail = SKColor.Parse("#C3CAD2");
        public static readonly SKColor Version = SKColor.Parse("#D4D9DF");
        public static readonly SKColor PreRelease = SKColor.Parse("#FFB41C");

        /// <summary>The progress bar: its translucent track, its fill brightening to the leading edge, and the fill's glow.</summary>
        public static readonly SKColor Track = SKColor.Parse("#A62A587A");
        public static readonly Stop[] Fill = [new(SKColor.Parse("#00DDFE"), 0), new(SKColor.Parse("#03FAFF"), 0.4f), new(SKColor.Parse("#4DFDFD"), 0.96f), new(SKColor.Parse("#B1F9FD"), 1)];
        public static readonly SKColor FillGlow = SKColor.Parse("#CC0090E0");
        public static readonly SKColor FillSheen = SKColor.Parse("#B5FEFE");

        /// <summary>
        /// The README lockup (the mark with its corona, BLUESTONE, and PRE-RELEASE on a clear ground): its text on a dark
        /// page and on a light one.
        /// </summary>
        public static readonly SKColor LockupTitleOnDark = SKColors.White;
        public static readonly SKColor LockupTagOnDark = SKColor.Parse("#FFB41C");
        public static readonly SKColor LockupTitleOnLight = SKColors.Black;
        public static readonly SKColor LockupTagOnLight = SKColor.Parse("#4A4F57");

        /// <summary>About's scrim under the small print, so the stone's fractures do not run through it.</summary>
        public static readonly Stop[] Scrim = [new(SKColor.Parse("#00040508"), 0), new(SKColor.Parse("#D0040508"), 0.45f), new(SKColor.Parse("#E8040508"), 1)];
    }

    /// <summary>
    /// The obsidian slab behind the splash (MarbleSlab), measured from the reference. Positions are fractions of the slab
    /// (x of its width, y of its height; 0,0 top left); lengths are fractions of its height.
    /// </summary>
    public static class Marble
    {
        /// <summary>
        /// The stone: its darkest shadow, its body, the blue its lit edges take (midnight), and the steel of the brightest
        /// lips where they catch the light full on.
        /// </summary>
        public static readonly SKColor Deep = SKColor.Parse("#000204");
        public static readonly SKColor Body = SKColor.Parse("#02101A");
        public static readonly SKColor Edge = SKColor.Parse("#0B2D44");
        public static readonly SKColor Lip = SKColor.Parse("#233B48");

        /// <summary>Lips lit by the fractures and the stone beside them.</summary>
        public static readonly SKColor CyanLip = SKColor.Parse("#1A78B8");
        public static readonly SKColor AmberLip = SKColor.Parse("#C85603");

        /// <summary>The fractures, cool and warm: the halo round them, their saturated sheath, and their white-hot core.</summary>
        public static readonly SKColor CyanHalo = SKColor.Parse("#0177CE");
        public static readonly SKColor CyanSheath = SKColor.Parse("#0BFDFC");
        public static readonly SKColor CyanCore = SKColor.Parse("#E9FFFE");
        public static readonly SKColor AmberHalo = SKColor.Parse("#B33C00");
        public static readonly SKColor AmberSheath = SKColor.Parse("#FF9A0C");
        public static readonly SKColor AmberCore = SKColor.Parse("#FFF2A8");

        /// <summary>The slab's thin glass rim, catching more light along the top.</summary>
        public static readonly SKColor Rim = SKColor.Parse("#8FB5C7");

        /// <summary>The strata rise to the right at this angle, in degrees above horizontal.</summary>
        public const float StrataDegrees = 33;

        /// <summary>Terraces per slab height across the strata (each about 27 logical pixels): broad, layered plates.</summary>
        public const float Terraces = 10;

        /// <summary>The key light: grazing, from the upper left, across the strata (toward the light; z is up).</summary>
        public static readonly SKPoint3 KeyLight = new(-0.494f, -0.760f, 0.423f);

        /// <summary>
        /// The fractures' trunks: from one point to another (slab fractions), the light (0 cyan, 1 amber), how strongly
        /// they show, and how many branches fork off them. Each launch moves the ends a little and redraws every kink and
        /// branch, but the composition holds: cyan in the top-left wedge, amber in the right-hand quarter.
        /// </summary>
        public static readonly Trunk[] Trunks =
        [
            new(new(-0.02f, 0.36f), new(0.25f, -0.03f), Warm: 0, Strength: 1, Branches: 5),
            new(new(-0.02f, 0.13f), new(0.11f, -0.02f), Warm: 0, Strength: 0.55f, Branches: 1),
            new(new(0.80f, 0.30f), new(1.02f, 0.05f), Warm: 1, Strength: 0.85f, Branches: 3),
            new(new(0.76f, 1.03f), new(0.98f, 0.66f), Warm: 1, Strength: 1, Branches: 5),
            new(new(0.85f, 0.68f), new(1.02f, 0.57f), Warm: 1, Strength: 0.85f, Branches: 3),
            new(new(0.69f, 0.81f), new(0.88f, 0.72f), Warm: 1, Strength: 0.55f, Branches: 2),
        ];

        /// <summary>
        /// The calm areas behind the wordmark and the start-up text (left, top, right, bottom), feathered over 0.12 of the
        /// slab. No fracture crosses the title's, nor About's small print.
        /// </summary>
        public static readonly SKRect CalmTitle = new(0.40f, 0.28f, 0.97f, 0.58f);
        public static readonly SKRect CalmFooter = new(0.04f, 0.70f, 0.64f, 0.97f);

        /// <summary>About's title sits higher, and its small print runs the slab's width, so its calm areas follow.</summary>
        public static readonly SKRect CalmAboutTitle = new(0.38f, 0.12f, 0.97f, 0.42f);
        public static readonly SKRect CalmAboutFooter = new(0.04f, 0.62f, 0.98f, 0.97f);

        /// <summary>No fracture comes near the wordmark and version line: their bounds plus about 12 logical pixels.</summary>
        public static readonly SKRect KeepOutTitle = new(0.42f, 0.29f, 0.97f, 0.58f);

        /// <summary>How the calm areas quiet the stone: its brightness and its contrast, as fractions.</summary>
        public const float CalmBrightness = 0.65f;
        public const float CalmContrast = 0.45f;

        /// <summary>How brightly the fractures' halo, sheath, and core show (amber cores are a little softer).</summary>
        public const float HaloGain = 1.4f;
        public const float SheathGain = 1f;
        public const float CoreGain = 1f;
        public const float AmberCoreGain = 1f;

        /// <summary>A fracture's trunk (see <see cref="Trunks"/>).</summary>
        public readonly record struct Trunk(SKPoint From, SKPoint To, float Warm, float Strength, int Branches);
    }

    /// <summary>A point <paramref name="t"/> gem radii along the unit direction (<paramref name="x"/>, <paramref name="y"/>).</summary>
    private static SKPoint Along(float x, float y, float t) => new(x * t, y * t);

    private static SKColor Rgba(string hex, float alpha) => SKColor.Parse(hex).WithAlpha((byte)Math.Round(alpha * 255));
}
