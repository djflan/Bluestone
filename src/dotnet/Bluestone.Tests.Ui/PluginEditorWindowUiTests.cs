using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Bluestone.Application.Editing;
using Bluestone.Application.Plugins;
using Bluestone.Application.Sessions;
using Bluestone.Desktop.Theme;
using Bluestone.Desktop.Views;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol;
using Bluestone.Plugins.Scanning;
using Bluestone.Presentation;

namespace Bluestone.Tests.Ui;

/// <summary>
/// A real plugin editor (an installed VST3, in its worker) following the selected track, pinned, and sending its keys to
/// Bluestone, with the device panel's pin and keyboard toggles. Runs on macOS and Windows desktops where the plugin is installed.
/// </summary>
public sealed class PluginEditorWindowUiTests
{
    [Fact]
    public Task EditorHeaderStyle_FollowsTokensAndGlowSettings() => HeadlessApp.RunAsync(async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "Bluestone-header-test", Guid.NewGuid().ToString("N"));
        await using var manager = new PluginHostManager(new PluginHostOptions { DataDirectory = directory });
        await using var app = await AppUnderTest.OpenAsync(plugins: session => new PluginDeviceHost(manager, session, []));
        var windows = app.ViewModel.EditorWindows!;
        var oldOn = Glow.IsOn;
        var oldStrength = Glow.Strength;
        try
        {
            Glow.Use(true, 1.5);
            Assert.Equal(Palette.PanelHeader.ToUInt32() & 0xFFFFFF, windows.HeaderStyle.Background);
            Assert.Equal(Palette.TextMuted.ToUInt32() & 0xFFFFFF, windows.HeaderStyle.Unlit);
            Assert.Equal(Palette.Accent.ToUInt32() & 0xFFFFFF, windows.HeaderStyle.Lit);
            Assert.Equal((ushort)150, windows.HeaderStyle.GlowStrengthPercent);
            Glow.Use(false, 1.5);
            Assert.Equal((ushort)0, windows.HeaderStyle.GlowStrengthPercent);
        }
        finally
        {
            Glow.Use(oldOn, oldStrength);
        }
    });

    private static (string ModulePath, string Name) InstalledPlugin()
    {
        if (OperatingSystem.IsWindows())
        {
            return (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "VST3", "FabFilter Pro-Q 3.vst3"), "Pro-Q 3");
        }

        return ("/Library/Audio/Plug-Ins/VST3/DPA_Reverside.vst3", "REVERSIDE");
    }

    [Fact]
    public Task AnEditor_FollowsTheSelectedTrack_UnlessPinned_AndItsPanelShowsPinAndKeyboard() => HeadlessApp.RunAsync(async () =>
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() || OperatingSystem.IsWindows(), "Editor windows are verified on macOS and Windows only.");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("CI") == "true", "CI runners have no plugins and no desktop session.");
        var (modulePath, name) = InstalledPlugin();
        Assert.SkipUnless(Directory.Exists(modulePath) || File.Exists(modulePath), $"{name} is not installed at {modulePath}.");
        var directory = Path.Combine(AppContext.BaseDirectory, "plugin-data", Guid.NewGuid().ToString("N"));
        using var scanner = new PluginScanner(new PluginScannerOptions(Path.Combine(directory, "scan")) { ScanTimeout = TimeSpan.FromSeconds(60) });
        var plugin = (await scanner.RescanAsync(modulePath, ignoreQuarantine: true, TestContext.Current.CancellationToken)).Plugins.Single(p => p.DisplayName == name);
        await using var manager = new PluginHostManager(new PluginHostOptions { DataDirectory = directory, RequestTimeout = TimeSpan.FromSeconds(30) });
        var session = new ProjectSession();
        session.Execute(ProjectCommands.AddTrack(Bluestone.Domain.Sequencing.Track.Create("Vocal", Bluestone.Domain.Sequencing.TrackRole.Hybrid)));
        session.Execute(ProjectCommands.AddTrack(Bluestone.Domain.Sequencing.Track.Create("Drums", Bluestone.Domain.Sequencing.TrackRole.Hybrid)));
        PluginDeviceHost? host = null;
        using var keyboardProvider = new ComputerKeyboardProvider(SystemMonotonicClock.Instance);
        var keyboard = new ComputerKeyboardViewModel(keyboardProvider);
        await using var app = await AppUnderTest.OpenAsync(session, s =>
        {
            host = new PluginDeviceHost(manager, s, [plugin]);
            host.SetAvailable([plugin], ImmutableDictionary<PluginIdentity, string>.Empty.Add(plugin, modulePath));
            return host;
        }, keyboard: keyboard);
        app.Window.Width = 1440;
        app.Window.Height = 900;
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.Settle();
        var view = app.ViewModel.DeviceView!;
        view.InsertAt(0, PluginDeviceHost.DefinitionOf(plugin));
        app.Settle();
        await AppUnderTest.WaitUntilAsync(() => view.Devices.Count == 1 && view.Devices[0].CanOpenEditor, "the plugin to run");
        var device = view.Devices[0].Id;
        var windows = app.ViewModel.EditorWindows!;

        try
        {
            await view.Devices[0].OpenEditorCommand.ExecuteAsync(null);
            app.Settle();
            Assert.True(host!.IsEditorOpen(device));
            var panel = view.Devices[0];
            Assert.True(panel.IsEditorOpen);
            Assert.True(panel.CanPinEditor);
            Assert.True(panel.CanRouteEditorKeys);

            // Another track: the editor hides (its instance and editor stay); back: it returns.
            app.ViewModel.Select(app.ViewModel.Tracks[1]);
            await AppUnderTest.WaitUntilAsync(() => windows.IsHiddenByFollow(device), "the editor to hide");
            Assert.True(host.IsEditorOpen(device));
            app.ViewModel.Select(app.ViewModel.Tracks[0]);
            await AppUnderTest.WaitUntilAsync(() => !windows.IsHiddenByFollow(device), "the editor to come back");

            // Pinned, it stays; keys go to Bluestone on request.
            windows.SetPinned(device, true);
            Assert.True(await windows.SetKeysToBluestoneAsync(device, true));
            app.Settle();
            Assert.True(view.Devices[0].IsEditorPinned);
            Assert.True(view.Devices[0].EditorKeysToBluestone);
            var docked = app.Find<ContentControl>("DockedDeviceView").GetVisualDescendants().OfType<DeviceViewControl>().Single();
            var toggles = docked.GetVisualDescendants().OfType<ToggleButton>().Where(t => t.IsEffectivelyVisible && t.Classes.Contains("tiny")).ToList();
            Assert.Equal(2, toggles.Count);
            Assert.All(toggles, t => Assert.True(t.IsChecked));
            Assert.True(File.Exists(app.SaveFrame("editor-pinned-keys")));

            app.ViewModel.Select(app.ViewModel.Tracks[1]);
            app.Settle();
            await Task.Delay(300);
            Assert.False(windows.IsHiddenByFollow(device));
        }
        finally
        {
            await host!.CloseEditorAsync(device);
        }
    });
}
