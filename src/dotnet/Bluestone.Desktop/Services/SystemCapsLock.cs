using System.Runtime.InteropServices;

namespace Bluestone.Desktop.Services;

/// <summary>Reads the system Caps Lock state without changing it. Linux reads must run off the UI thread.</summary>
internal static partial class SystemCapsLock
{
    private const int VkCapital = 0x14;
    private const ulong MacAlphaShift = 1UL << 16;
    private static int _reportedFailure;

    /// <summary>Milliseconds on the same OS uptime clock as native editor input events.</summary>
    public static uint InputTime()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (MachTimebaseInfo(out var info) != 0 || info.Denominator == 0)
            {
                throw new InvalidOperationException("The macOS input clock could not be read.");
            }
            return unchecked((uint)(ulong)(MachAbsoluteTime() * ((double)info.Numerator / info.Denominator) / 1_000_000));
        }

        return unchecked((uint)Environment.TickCount64);
    }

    public static bool? Read()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return (GetKeyState(VkCapital) & 1) != 0;
            }

            if (OperatingSystem.IsMacOS())
            {
                return (CGEventSourceFlagsState(0) & MacAlphaShift) != 0;
            }

            if (OperatingSystem.IsLinux())
            {
                return ReadX11() ?? Failed("the X11 Caps Lock indicator is unavailable");
            }

            return Failed("the platform is unsupported");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return Failed(ex.Message);
        }
    }

    private static bool? ReadX11()
    {
        var display = XOpenDisplay(null);
        if (display == 0)
        {
            return null;
        }

        try
        {
            var indicator = XInternAtom(display, "Caps Lock", 1);
            return indicator != 0 && XkbGetNamedIndicator(display, indicator, 0, out var state, 0, 0) != 0
                ? state != 0
                : null;
        }
        finally
        {
            _ = XCloseDisplay(display);
        }
    }

    private static bool? Failed(string reason)
    {
        if (Interlocked.Exchange(ref _reportedFailure, 1) == 0)
        {
            System.Diagnostics.Trace.TraceWarning($"The system Caps Lock state could not be read: {reason}");
        }

        return null;
    }

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int key);

    [StructLayout(LayoutKind.Sequential)]
    private struct Timebase
    {
        public uint Numerator;
        public uint Denominator;
    }

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mach_absolute_time")]
    private static partial ulong MachAbsoluteTime();

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mach_timebase_info")]
    private static partial int MachTimebaseInfo(out Timebase info);

    [LibraryImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    private static partial ulong CGEventSourceFlagsState(int stateId);

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string? displayName);

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nuint XInternAtom(nint display, string name, int onlyIfExists);

    [LibraryImport("libX11.so.6")]
    private static partial int XkbGetNamedIndicator(nint display, nuint name, nint index, out int state, nint map, nint real);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);
}
