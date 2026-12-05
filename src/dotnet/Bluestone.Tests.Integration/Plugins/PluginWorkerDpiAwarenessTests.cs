using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Bluestone.Tests.Integration.Plugins;

/// <summary>
/// The plugin worker is per-monitor (V2) DPI aware, so Windows does not stretch plugin editors on scaled displays and
/// plugins are told the real content scale (issue #187). Checks a real worker process, not the manifest text.
/// </summary>
public sealed class PluginWorkerDpiAwarenessTests
{
    // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, a pseudo-handle.
    private static readonly nint PerMonitorAwareV2 = -4;

    [Fact]
    public void TheWorkerProcessIsPerMonitorV2DpiAware()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPI awareness is a Windows process setting.");
        var worker = Path.Combine(AppContext.BaseDirectory, "Bluestone.PluginWorker.exe");
        Assert.True(File.Exists(worker), $"The worker was not built beside the tests: {worker}");

        // Valid arguments and no launch token on standard input: the worker waits for the token, so it stays alive.
        var start = new ProcessStartInfo(worker, ["--mode", "host", "--pipe", $"bluestone-dpi-test-{Guid.NewGuid():N}"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The worker did not start.");
        try
        {
            // The awareness comes from the manifest as the process starts; allow a busy machine time to get there.
            var deadline = Stopwatch.StartNew();
            var aware = false;
            while (!aware && !process.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                var context = GetDpiAwarenessContextForProcess(process.Handle);
                aware = context != 0 && AreDpiAwarenessContextsEqual(context, PerMonitorAwareV2);
                if (!aware)
                {
                    Thread.Sleep(20);
                }
            }

            Assert.False(process.HasExited, "The worker exited before its DPI awareness could be read.");
            Assert.True(aware, "The worker is not per-monitor V2 DPI aware; plugin editors would be blurry on scaled displays.");
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }
    }

    // Windows 10 1803 and later.
    [DllImport("user32.dll")]
    private static extern nint GetDpiAwarenessContextForProcess(nint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AreDpiAwarenessContextsEqual(nint first, nint second);
}
