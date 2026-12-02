using System.Reflection;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Scanning;
using static Bluestone.Tests.Integration.Plugins.PluginTestHost;

namespace Bluestone.Tests.Integration.Plugins;

/// <summary>
/// Plugin editors in their worker's window, with installed plugins that have one, on macOS or Windows with a desktop session
/// (skipped on CI, whose runners have no plugins and no display). The editor opens and closes on request;
/// when its worker is killed the window goes with the process, the instance reports a crash, and after a restart the
/// editor opens again. A window of Bluestone's shows the header it is told; a window the plugin owns has none.
/// </summary>
[Collection(PluginProcessTests.Name)]
public sealed class PluginEditorTests
{
    public static TheoryData<string, string, string> WithEditors()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
            return new()
            {
                { "vst3", Path.Combine(common, "VST3", "FabFilter Pro-Q 3.vst3"), "Pro-Q 3" },
                { "clap", Path.Combine(common, "CLAP", "Surge Synth Team", "Surge XT.clap"), "Surge XT" },
            };
        }

        return new()
        {
            { "vst3", "/Library/Audio/Plug-Ins/VST3/DPA_Reverside.vst3", "REVERSIDE" },
            { "clap", Path.Combine(home, "Library/Audio/Plug-Ins/CLAP/Airwindows Consolidated.clap"), "Airwindows Consolidated" },
        };
    }

    [Theory]
    [MemberData(nameof(WithEditors))]
    public async Task AnEditor_OpensAndCloses_DiesWithItsWorker_AndOpensAgainAfterARestart(string format, string modulePath, string name)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), "Editor windows are verified on macOS and Windows only.");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("CI") == "true", "CI runners have no plugins and no desktop session.");
        Assert.SkipUnless(Directory.Exists(modulePath) || File.Exists(modulePath), $"{name} ({format}) is not installed at {modulePath}.");
        await using var host = new PluginTestHost();
        using var scanner = new PluginScanner(new PluginScannerOptions(Path.Combine(host.Directory, "scan")) { ScanTimeout = TimeSpan.FromSeconds(60) });
        var plugin = (await scanner.RescanAsync(modulePath, ignoreQuarantine: true, Ct)).Plugins.Single(p => p.DisplayName == name);
        var instance = await host.CreateRunningAsync(new PluginInstanceRequest(plugin, 48_000, 256, 2, 2) { ModulePath = modulePath });

        await instance.OpenEditorAsync(name, Ct);
        Assert.True(instance.IsEditorOpen);
        var oldGeneration = instance.EditorGeneration;
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => instance.OpenEditorAsync(name, canceled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => instance.CloseEditorAsync(canceled.Token));
        }

        Assert.True(instance.IsEditorOpen);
        Assert.Equal(oldGeneration, instance.EditorGeneration);

        var worker = instance.Link!.Worker;
        // Hold the writer so cancellation lands after generation assignment but before the request is sent.
        var writeGate = Assert.IsType<SemaphoreSlim>(worker.GetType()
            .GetField("_writeLock", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(worker));
        using (var canceled = new CancellationTokenSource())
        {
            await writeGate.WaitAsync(Ct);
            Task opening;
            try
            {
                opening = instance.OpenEditorAsync(name, canceled.Token);
                canceled.Cancel();
            }
            finally
            {
                writeGate.Release();
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        }

        Assert.False(instance.IsEditorOpen);
        var oldEditor = await host.Manager.RequestAsync(worker, new SetEditorVisible(instance.Id, true, oldGeneration), Ct);
        Assert.Equal(ErrorCode.InvalidRequest, Assert.IsType<ErrorReply>(oldEditor).Code);
        await instance.OpenEditorAsync(name, Ct);
        oldGeneration = instance.EditorGeneration;
        await instance.OpenEditorAsync(name, Ct);
        Assert.True(instance.EditorGeneration > oldGeneration);
        ProtocolMessage[] stale =
        [
            new OpenEditor(instance.Id, name, oldGeneration),
            new CloseEditor(instance.Id, oldGeneration),
            new SetEditorVisible(instance.Id, false, oldGeneration),
            new SetEditorKeyboard(instance.Id, true, oldGeneration),
            new SetEditorHeader(instance.Id, EditorButtonState.On, EditorButtonState.On, EditorButtonState.On, default, oldGeneration),
        ];
        foreach (var request in stale)
        {
            var reply = await host.Manager.RequestAsync(worker, request, Ct);
            Assert.Equal(ErrorCode.InvalidRequest, Assert.IsType<ErrorReply>(reply).Code);
        }

        await instance.CloseEditorAsync(Ct);
        Assert.False(instance.IsEditorOpen);
        await instance.OpenEditorAsync(name, Ct);
        Assert.True(instance.IsEditorOpen);

        KillProcess(instance.WorkerProcessId!.Value);
        await WaitForStateAsync(instance, PluginInstanceState.Unavailable);
        Assert.Equal(UnavailableReason.Crashed, instance.Status.Reason);
        Assert.False(instance.IsEditorOpen);

        Assert.Equal(PluginInstanceState.Running, (await instance.RestartAsync(Ct)).State);
        host.Track(instance);
        Assert.False(instance.IsEditorOpen);
        await instance.OpenEditorAsync(name, Ct);
        Assert.True(instance.IsEditorOpen);
        await instance.CloseEditorAsync(Ct);
    }

    [Theory]
    [MemberData(nameof(WithEditors))]
    public async Task AnEditor_HidesAndShowsAgain_AndSendsItsKeysToTheHostWhenAsked_ThroughARestart(string format, string modulePath, string name)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), "Editor windows are verified on macOS and Windows only.");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("CI") == "true", "CI runners have no plugins and no desktop session.");
        Assert.SkipUnless(Directory.Exists(modulePath) || File.Exists(modulePath), $"{name} ({format}) is not installed at {modulePath}.");
        await using var host = new PluginTestHost();
        using var scanner = new PluginScanner(new PluginScannerOptions(Path.Combine(host.Directory, "scan")) { ScanTimeout = TimeSpan.FromSeconds(60) });
        var plugin = (await scanner.RescanAsync(modulePath, ignoreQuarantine: true, Ct)).Plugins.Single(p => p.DisplayName == name);
        var instance = await host.CreateRunningAsync(new PluginInstanceRequest(plugin, 48_000, 256, 2, 2) { ModulePath = modulePath });

        // Nothing to hide or route before the editor is open.
        Assert.False(await instance.SetEditorKeyboardAsync(true, Ct));

        await instance.OpenEditorAsync(name, Ct);
        await instance.SetEditorVisibleAsync(false, Ct);
        Assert.True(instance.IsEditorOpen);
        await instance.SetEditorVisibleAsync(true, Ct);
        Assert.True(instance.IsEditorOpen);

        // CLAP editors embedded in a worker window can route keys; a floating CLAP editor (its own window) cannot.
        var routed = await instance.SetEditorKeyboardAsync(true, Ct);
        Assert.True(routed || format == "clap", "A VST3 editor in a worker window must route its keys.");
        Assert.True(await instance.SetEditorKeyboardAsync(false, Ct) || !routed);

        KillProcess(instance.WorkerProcessId!.Value);
        await WaitForStateAsync(instance, PluginInstanceState.Unavailable);
        Assert.False(await instance.SetEditorKeyboardAsync(true, Ct));
        Assert.Equal(PluginInstanceState.Running, (await instance.RestartAsync(Ct)).State);
        host.Track(instance);
        await instance.OpenEditorAsync(name, Ct);
        Assert.Equal(routed, await instance.SetEditorKeyboardAsync(true, Ct));
        await instance.CloseEditorAsync(Ct);
    }

    [Theory]
    [MemberData(nameof(WithEditors))]
    public async Task AnEditorWindow_ShowsTheHeaderItIsTold_UnlessThePluginOwnsIt_ThroughARestart(string format, string modulePath, string name)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), "Editor windows are verified on macOS and Windows only.");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("CI") == "true", "CI runners have no plugins and no desktop session.");
        Assert.SkipUnless(Directory.Exists(modulePath) || File.Exists(modulePath), $"{name} ({format}) is not installed at {modulePath}.");
        await using var host = new PluginTestHost();
        using var scanner = new PluginScanner(new PluginScannerOptions(Path.Combine(host.Directory, "scan")) { ScanTimeout = TimeSpan.FromSeconds(60) });
        var plugin = (await scanner.RescanAsync(modulePath, ignoreQuarantine: true, Ct)).Plugins.Single(p => p.DisplayName == name);
        var instance = await host.CreateRunningAsync(new PluginInstanceRequest(plugin, 48_000, 256, 2, 2) { ModulePath = modulePath });
        var theme = new EditorHeaderTheme(0x19191B, 0x6E6E75, 0x4C8DDB, 0x4E4E54, 100);

        Assert.False(await instance.SetEditorHeaderAsync(EditorButtonState.Off, EditorButtonState.Off, EditorButtonState.Off, theme, Ct), "No editor is open yet.");

        await instance.OpenEditorAsync(name, Ct);
        var shown = await instance.SetEditorHeaderAsync(EditorButtonState.On, EditorButtonState.Off, EditorButtonState.Unavailable, theme, Ct);
        Assert.True(shown || format == "clap", "A VST3 editor is in a worker window, which has a header.");
        Assert.Equal(shown, await instance.SetEditorHeaderAsync(EditorButtonState.Off, EditorButtonState.Hidden, EditorButtonState.On, theme, Ct));
        await instance.SetEditorVisibleAsync(false, Ct);
        Assert.Equal(shown, await instance.SetEditorHeaderAsync(EditorButtonState.On, EditorButtonState.On, EditorButtonState.Off, theme, Ct));
        await instance.SetEditorVisibleAsync(true, Ct);

        KillProcess(instance.WorkerProcessId!.Value);
        await WaitForStateAsync(instance, PluginInstanceState.Unavailable);
        Assert.False(await instance.SetEditorHeaderAsync(EditorButtonState.Off, EditorButtonState.Off, EditorButtonState.Off, theme, Ct));
        Assert.Equal(PluginInstanceState.Running, (await instance.RestartAsync(Ct)).State);
        host.Track(instance);
        await instance.OpenEditorAsync(name, Ct);
        Assert.Equal(shown, await instance.SetEditorHeaderAsync(EditorButtonState.Off, EditorButtonState.On, EditorButtonState.Off, theme, Ct));
        await instance.CloseEditorAsync(Ct);
    }
}
