using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Input;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// What every clip lamp in a Device View says and does alike: the seams', the Out card's, and the Out strip's. A click
/// clears that lamp; Alt-click (or Alt+Delete, or the context menu) clears every lamp in the chain.
/// </summary>
internal static class ClipLamp
{
    /// <summary>The context menu item that clears every clip in the chain.</summary>
    public const string ClearAllHeader = "Clear All Clips in Chain";

    /// <summary>The gesture that clears every clip in the chain from a focused lamp.</summary>
    public static KeyGesture ClearAllGesture { get; } = new(Key.Delete, KeyModifiers.Alt);

    /// <summary>Whether a click with <paramref name="modifiers"/> asks to clear the whole chain.</summary>
    public static bool IsClearAll(KeyModifiers modifiers) => modifiers.HasFlag(KeyModifiers.Alt);

    /// <summary>
    /// A lit lamp's tooltip: how far over it went (when its held peak still shows it), then how to clear it.
    /// <paramref name="scope"/> names where a click clears ("here and in the Mixer"); null for just this lamp.
    /// </summary>
    public static string Tip(double holdDb, string? scope = null)
    {
        var head = holdDb > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Clipped · peak +{holdDb:0.0} dBFS")
            : "Clipped · a peak passed 0 dBFS";
        var click = scope is null ? "Click to clear" : $"Click to clear, {scope}";
        return $"{head}\n{click}\nAlt-click clears every clip in the chain";
    }

    /// <summary>The Out strip's lamp tooltip from its held peak (dB): one channel, so a click clears it in the Mixer too.</summary>
    public static IValueConverter StripTip { get; } =
        new FuncValueConverter<double, string>(hold => Tip(hold, "here and in the Mixer"));
}
