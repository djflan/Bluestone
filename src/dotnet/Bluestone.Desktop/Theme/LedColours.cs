using Avalonia.Media;
using Avalonia.Media.Immutable;
using Bluestone.Desktop.Controls;
using Bluestone.Presentation;

namespace Bluestone.Desktop.Theme;

/// <summary>
/// Single LED colours the musician can choose (Settings ▸ Display): the MIDI LED, lit while notes are held at a chain
/// junction, and the peak marker a mixer Peak + RMS meter draws for a current peak inside its lit RMS body. Controls cache what they build from it and rebuild on <see cref="Changed"/>. UI thread only.
/// </summary>
public static class LedColours
{
    private static readonly IImmutableSolidColorBrush?[] MidiLamps = new IImmutableSolidColorBrush?[LedLevels.Steps + 1];

    /// <summary>The MIDI LED's default: Dark Sodalite's <see cref="ThemeDefinition.DefaultMidiColor"/>, the accent.</summary>
    public static Color DefaultMidi { get; } = Color.Parse(ThemeDefinition.DefaultMidiColor);

    /// <summary>The colour of a lit MIDI LED.</summary>
    public static Color Midi { get; private set; } = DefaultMidi;

    /// <summary>The peak marker's default: Dark Sodalite's <see cref="ThemeDefinition.DefaultPeakMarkerColor"/>.</summary>
    public static Color DefaultPeakMarker { get; } = Color.Parse(ThemeDefinition.DefaultPeakMarkerColor);

    /// <summary>The colour of the current-peak marker inside a Peak + RMS meter's lit RMS body.</summary>
    public static Color PeakMarker { get; private set; } = DefaultPeakMarker;

    /// <summary>Whether Peak + RMS meters draw the peak marker at all.</summary>
    public static bool ShowPeakMarker { get; private set; } = true;

    /// <summary>Whether dBFS meters mark 0 dB with a quiet notch either side of the well, so the space above reads as headroom.</summary>
    public static bool ShowZeroDbNotch { get; private set; } = true;

    // One brush for the current marker color, so previewing colors never grows a shared cache.
    internal static IImmutableSolidColorBrush PeakMarkerBrush { get; private set; } = new ImmutableSolidColorBrush(DefaultPeakMarker);

    /// <summary>Raised on the UI thread after <see cref="UseMidi"/>, <see cref="UsePeakMarker"/>, or <see cref="UseZeroDbNotch"/> changes anything.</summary>
    public static event EventHandler? Changed;

    // The MIDI LED's lens has only the quantized fade steps, shared by every junction and preview for the current MIDI
    // colour: at step 0 the well with only a trace of the colour (IdleMidiShare), so an idle LED reads off; lit and a little
    // hot at the top step.
    /// <summary>How much of the MIDI colour an idle (step 0) lens keeps over the well: enough to show it is a lamp, never lit.</summary>
    internal const double IdleMidiShare = 0.15;

    internal static IImmutableSolidColorBrush MidiLamp(int step)
    {
        if (MidiLamps[step] is not { } brush)
        {
            var lit = Palette.Blend(Midi, Colors.White, 0.1);
            var unlit = Palette.Blend(Palette.Well, Midi, IdleMidiShare);
            brush = new ImmutableSolidColorBrush(Palette.Blend(unlit, lit, step / (double)LedLevels.Steps));
            MidiLamps[step] = brush;
        }

        return brush;
    }

    /// <summary>Uses <paramref name="colour"/> ("#RRGGBB") for the MIDI LED; null or anything else restores the default. Raises nothing when it is the same.</summary>
    public static void UseMidi(string? colour)
    {
        var next = SignalGradient.IsColour(colour) ? Color.Parse(colour!) : DefaultMidi;
        if (next == Midi)
        {
            return;
        }

        Midi = next;
        Array.Clear(MidiLamps);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Shows the 0 dB notch on dBFS meters or not. Raises nothing when it is the same.</summary>
    public static void UseZeroDbNotch(bool show)
    {
        if (show == ShowZeroDbNotch)
        {
            return;
        }

        ShowZeroDbNotch = show;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// Shows the peak marker or not, in <paramref name="colour"/> ("#RRGGBB"; null or anything else restores the default).
    /// Raises nothing when neither changes.
    /// </summary>
    public static void UsePeakMarker(bool show, string? colour)
    {
        var next = SignalGradient.IsColour(colour) ? Color.Parse(colour!) : DefaultPeakMarker;
        if (next == PeakMarker && show == ShowPeakMarker)
        {
            return;
        }

        if (next != PeakMarker)
        {
            PeakMarker = next;
            PeakMarkerBrush = new ImmutableSolidColorBrush(next);
        }

        ShowPeakMarker = show;
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
