using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Bluestone.Desktop.Controls;
using Bluestone.Desktop.Theme;
using Bluestone.Playback;
using Bluestone.Presentation;
using SkiaSharp;

namespace Bluestone.Tests.Ui;

/// <summary>The workspace tools use transport-style lit glyphs without changing their geometry or behavior.</summary>
public sealed class WorkspaceToolbarTests
{
    private static readonly string[] CommandTools = ["Browser", "Mixer", "Editors"];

    [Theory]
    [InlineData(1040, 700, "compact")]
    [InlineData(1440, 900, "normal")]
    public Task WorkspaceTools_HaveSpacedLitGlyphs_AtBothSizes(double width, double height, string size) =>
        HeadlessApp.RunAsync(async () =>
        {
            await using var app = await AppUnderTest.OpenAsync(nativeMenuBar: true);
            app.Window.Width = width;
            app.Window.Height = height;
            ShowReferenceState(app);
            MoveAway(app);

            var tools = new[] { Tool(app, "Inspector"), Tool(app, "Browser"), Tool(app, "Mixer"), Tool(app, "Editors") };
            Assert.All(tools, tool => Assert.True(tool.IsEffectivelyVisible));
            // Mixer and Editors sit side by side in the top bar; Inspector and Browser sit at the status line's ends.
            var topBar = tools[2..];
            Assert.All(topBar, tool =>
            {
                Assert.Equal(28, tool.Bounds.Width);
                Assert.Equal(22, tool.Bounds.Height);
            });
            Assert.All(tools[..2], tool => Assert.True(tool.Bounds.Width >= 24 && tool.Bounds.Height >= 24));
            Assert.False(tools[0].IsChecked is true);
            Assert.All(tools.Skip(1), tool => Assert.True(tool.IsChecked is true));
            var workspaceFrame = app.SaveFrame($"toolbar-A-workspace-{size}");
            using var workspaceImage = SKBitmap.Decode(workspaceFrame);
            Assert.NotNull(workspaceImage);

            var gap = Assert.IsType<double>(app.Window.FindResource("Space.XS"));
            for (var i = 1; i < topBar.Length; i++)
            {
                var previousFace = Face(topBar[i - 1]);
                var currentFace = Face(topBar[i]);
                var previous = app.InWindow(previousFace, default);
                var current = app.InWindow(currentFace, default);
                Assert.InRange(current.X - previous.X - previousFace.Bounds.Width, gap - 0.01, gap + 0.01);
                var middleOfGap = new Point(previous.X + previousFace.Bounds.Width + gap / 2, previous.Y + previousFace.Bounds.Height / 2);
                var gapPixel = PixelAt(app, workspaceImage, middleOfGap);
                Assert.False(Near(gapPixel, ResourceColor(app, "Accent")));
                Assert.False(Near(gapPixel, ResourceColor(app, "State.SelectedSubtle")));
            }

            // The view toggles and Undo/Redo are separate groups split only by the toolbar's spacing, not leftover well padding.
            var undo = app.Window.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Undo");
            var groupSpacing = app.Find<StackPanel>("WorkspaceTools").Spacing;
            var groupGap = app.InWindow(undo, default).X - app.InWindow(topBar[^1], default).X - topBar[^1].Bounds.Width;
            Assert.InRange(groupGap, groupSpacing - 0.01, groupSpacing + 0.01);

            foreach (var tool in tools.Skip(1))
            {
                AssertLitGlyph(app, tool);
                AssertRenderedGlyph(app, workspaceImage, tool);
            }

            Assert.NotEqual(ResourceColor(app, "State.SelectedSubtle"), ColorOf(Face(tools[0]).Background));

            var settings = app.Find<ToggleButton>("SettingsButton");
            app.Click(settings);
            MoveAway(app);
            Assert.True(app.Window.Settings.IsOpen);
            Assert.True(settings.IsChecked is true);
            await app.SettleTransitionsAsync();
            // Open Settings lights its gear like the other workspace tools, rather than drawing a framed face.
            AssertLitGlyph(app, settings);
            var settingsFrame = app.SaveFrame($"toolbar-A-settings-{size}");
            using var settingsImage = SKBitmap.Decode(settingsFrame);
            Assert.NotNull(settingsImage);
            AssertRenderedGlyph(app, settingsImage, settings);
        });

    [Fact]
    public Task WorkspaceTool_ChangesOnlyItsLightWhenToggled() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(nativeMenuBar: true);
        ShowReferenceState(app);
        MoveAway(app);
        var browser = Tool(app, "Browser");
        var bounds = browser.Bounds;
        var origin = app.InWindow(browser, default);
        var icons = browser.GetVisualDescendants().OfType<PathIcon>().ToArray();
        var iconOrigin = app.InWindow(icons[1], default);
        AssertLitGlyph(app, browser);
        app.Click(browser);
        MoveAway(app);
        await app.SettleTransitionsAsync();
        Assert.False(browser.IsChecked is true);
        Assert.False(icons[1].IsVisible);
        Assert.True(icons[0].IsVisible);
        Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(icons[0].Foreground));
        Assert.Equal(1, icons[0].Opacity, 6);
        Assert.Equal(bounds, browser.Bounds);
        Assert.Equal(origin, app.InWindow(browser, default));
        Assert.Equal(iconOrigin, app.InWindow(icons[0], default));
        app.Click(browser);
        MoveAway(app);
        await app.SettleTransitionsAsync();
        AssertLitGlyph(app, browser);
        Assert.Equal(bounds, browser.Bounds);
        Assert.Equal(origin, app.InWindow(browser, default));
    });

    [Fact]
    public Task SingleGlyphTools_KeepReadableIdleAndFadeBetweenIdleAndLit() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync(nativeMenuBar: true);
        LedMotion.Fade = true;
        LedMotion.ReduceMotion = false;
        ShowReferenceState(app);
        MoveAway(app);

        var button = app.Window.GetVisualDescendants().OfType<Button>()
            .Single(control => AutomationProperties.GetName(control) == "New track");
        var lamp = Assert.Single(button.GetVisualDescendants().OfType<LedFade>());
        var glyph = Assert.IsType<PathIcon>(Assert.Single(lamp.Children));
        Assert.True(button.IsEffectivelyEnabled);
        Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(glyph.Foreground));
        Assert.Equal(1, glyph.Opacity, 6);

        var at = app.InWindow(button, new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
        app.Window.MouseMove(at);
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Primary"), ColorOf(glyph.Foreground));
        app.Window.MouseDown(at, MouseButton.Left);
        app.Settle();
        Assert.Equal(ResourceColor(app, "Accent"), ColorOf(glyph.Foreground));
        app.Window.MouseUp(at, MouseButton.Left);
        MoveAway(app);
        Assert.True(lamp.Lamp.IsRunning);
        clock.Frame(70);
        Assert.NotEqual(ResourceColor(app, "Accent"), ColorOf(glyph.Foreground));
        Assert.NotEqual(ResourceColor(app, "Text.Secondary"), ColorOf(glyph.Foreground));
        clock.Frame(140);
        Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(glyph.Foreground));
        Assert.Equal(1, glyph.Opacity, 6);

        // A hidden editor is still an enabled tool, not a disabled or near-invisible indicator.
        button.Classes.Add("tiny");
        button.Classes.Add("editorHidden");
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(glyph.Foreground));
        Assert.Equal(1, glyph.Opacity, 6);
        app.Window.MouseMove(at);
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Primary"), ColorOf(glyph.Foreground));
        MoveAway(app);

        button.IsEnabled = false;
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Disabled"), ColorOf(glyph.Foreground));
        Assert.Equal(1, lamp.Opacity, 6);
    });

    [Fact]
    public Task SingleGlyphToggle_HasReadableOffAndAccentOn_WithHoverAndDisabledStates() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync(nativeMenuBar: true);
        LedMotion.Fade = true;
        LedMotion.ReduceMotion = false;
        ShowReferenceState(app);
        app.ViewModel.LowerPane = LowerPane.PianoRoll;
        app.Settle();
        MoveAway(app);
        var toggle = app.Window.GetVisualDescendants().OfType<ToggleButton>()
            .Single(control => AutomationProperties.GetName(control) == "Snap");
        var lamp = Assert.Single(toggle.GetVisualDescendants().OfType<LedFade>());
        var glyph = Assert.IsType<PathIcon>(Assert.Single(lamp.Children));

        toggle.IsChecked = false;
        clock.Frame(1000);
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(glyph.Foreground));
        Assert.Equal(1, glyph.Opacity, 6);
        var at = app.InWindow(toggle, new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2));
        app.Window.MouseMove(at);
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Primary"), ColorOf(glyph.Foreground));
        toggle.IsChecked = true;
        app.Settle();
        Assert.Equal(ResourceColor(app, "Accent"), ColorOf(glyph.Foreground));
        MoveAway(app);
        toggle.IsChecked = false;
        clock.Frame(1070);
        Assert.NotEqual(ResourceColor(app, "Accent"), ColorOf(glyph.Foreground));
        Assert.NotEqual(ResourceColor(app, "Text.Secondary"), ColorOf(glyph.Foreground));
        clock.Frame(1140);
        Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(glyph.Foreground));

        foreach (var (fade, reduceMotion) in new[] { (false, false), (true, true) })
        {
            LedMotion.Fade = fade;
            LedMotion.ReduceMotion = reduceMotion;
            toggle.IsChecked = true;
            Assert.Equal(ResourceColor(app, "Accent"), ColorOf(glyph.Foreground));
            toggle.IsChecked = false;
            Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(glyph.Foreground));
            Assert.False(lamp.Lamp.IsRunning);
        }

        toggle.IsEnabled = false;
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Disabled"), ColorOf(glyph.Foreground));
        Assert.Equal(1, lamp.Opacity, 6);
    });

    [Fact]
    public Task TwoGlyphToggle_UsesReadableOffFace_AndKeepsAccentThroughRelease() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync(nativeMenuBar: true);
        LedMotion.Fade = true;
        LedMotion.ReduceMotion = false;
        ShowReferenceState(app);
        MoveAway(app);
        var toggle = Tool(app, "Inspector");
        var lamp = Assert.Single(toggle.GetVisualDescendants().OfType<LedFade>());
        var idle = Assert.IsType<PathIcon>(lamp.Children[0]);
        var lit = Assert.IsType<PathIcon>(lamp.Children[1]);
        Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(idle.Foreground));
        Assert.Equal(1, idle.Opacity, 6);

        var at = app.InWindow(toggle, new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2));
        app.Window.MouseMove(at);
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Primary"), ColorOf(idle.Foreground));
        app.Click(toggle);
        Assert.True(toggle.IsChecked is true);
        Assert.True(lit.IsVisible);
        Assert.Equal(ResourceColor(app, "Accent"), ColorOf(lit.Foreground));
        app.Click(toggle);
        MoveAway(app);
        Assert.True(idle.IsVisible);
        Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(idle.Foreground));
        Assert.Equal(ResourceColor(app, "Accent"), ColorOf(lit.Foreground));
        clock.Frame(30);
        Assert.InRange(lit.Opacity, 0.01, 0.99);
        clock.Frame(60);
        Assert.False(lit.IsVisible);
        Assert.Equal(1, idle.Opacity, 6);

        toggle.IsEnabled = false;
        app.Settle();
        Assert.Equal(ResourceColor(app, "Text.Disabled"), ColorOf(idle.Foreground));
        Assert.Equal(1, lamp.Opacity, 6);
    });

    [Fact]
    public Task GlyphTools_FollowThemeColorChanges() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(nativeMenuBar: true);
        ShowReferenceState(app);
        MoveAway(app);
        var button = app.Window.GetVisualDescendants().OfType<Button>()
            .Single(control => AutomationProperties.GetName(control) == "New track");
        var single = Assert.IsType<PathIcon>(Assert.Single(Assert.Single(button.GetVisualDescendants().OfType<LedFade>()).Children));
        var layered = Assert.Single(Tool(app, "Inspector").GetVisualDescendants().OfType<LedFade>());
        var idle = Assert.IsType<PathIcon>(layered.Children[0]);
        var lit = Assert.IsType<PathIcon>(layered.Children[1]);
        var shipped = Bluestone.Desktop.App.ShippedTheme!;
        var alternate = shipped with
        {
            Colors = shipped.Colors.SetItem("Text.SecondaryColor", "#B1B2B3").SetItem("Accent.Color", "#AA5522"),
        };
        try
        {
            ThemeApplier.Apply(alternate);
            app.Settle();
            Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(single.Foreground));
            Assert.Equal(ResourceColor(app, "Text.Secondary"), ColorOf(idle.Foreground));
            Assert.Equal(ResourceColor(app, "Accent"), ColorOf(lit.Foreground));
            var at = app.InWindow(button, new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
            app.Window.MouseMove(at);
            app.Window.MouseDown(at, MouseButton.Left);
            app.Settle();
            Assert.Equal(ResourceColor(app, "Accent"), ColorOf(single.Foreground));
            app.Window.MouseUp(at, MouseButton.Left);
        }
        finally
        {
            ThemeApplier.Apply(shipped);
        }
    });

    [Fact]
    public Task WorkspaceTools_RetainHoverPressedFocusDisabledAndToggleBehavior() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync(nativeMenuBar: true);
        app.Window.Width = 1440;
        app.Window.Height = 900;
        ShowReferenceState(app);
        MoveAway(app);

        var inspector = Tool(app, "Inspector");
        var at = app.InWindow(inspector, new Point(inspector.Bounds.Width / 2, inspector.Bounds.Height / 2));
        app.Window.MouseMove(at);
        app.Settle();
        Assert.Equal(Colors.Transparent, ColorOf(Face(inspector).Background));
        Assert.True(File.Exists(app.SaveFrame("toolbar-A-hover-unchecked")));

        app.Window.MouseDown(at, MouseButton.Left);
        app.Settle();
        Assert.Equal(ResourceColor(app, "State.Pressed"), ColorOf(Face(inspector).Background));
        Assert.True(File.Exists(app.SaveFrame("toolbar-A-pressed-unchecked")));
        app.Window.MouseUp(at, MouseButton.Left);
        app.Settle();
        Assert.True(app.ViewModel.IsInspectorVisible);
        Assert.True(inspector.IsChecked is true);
        Assert.Equal(Colors.Transparent, ColorOf(Face(inspector).Background));
        Assert.True(File.Exists(app.SaveFrame("toolbar-A-hover-checked")));

        app.Window.MouseDown(at, MouseButton.Left);
        app.Settle();
        Assert.Equal(ResourceColor(app, "State.Pressed"), ColorOf(Face(inspector).Background));
        Assert.Equal(new Thickness(0), Face(inspector).BorderThickness);
        app.Window.MouseUp(at, MouseButton.Left);
        app.Settle();
        Assert.False(inspector.IsChecked is true);
        app.Window.MouseDown(at, MouseButton.Left);
        app.Window.MouseUp(at, MouseButton.Left);
        app.Settle();
        Assert.True(inspector.IsChecked is true);

        MoveAway(app);
        Assert.True(Tool(app, "Browser").Focus(NavigationMethod.Pointer));
        Assert.True(inspector.Focus(NavigationMethod.Tab));
        app.Settle();
        Assert.Contains(":focus-visible", inspector.Classes);
        Assert.Null(inspector.FocusAdorner);
        // Focus is a neutral ring, never the aqua rim that means "on", so a focused toggle that is off cannot read as on.
        Assert.Equal(ResourceColor(app, "State.FocusOnLit"), ColorOf(Face(inspector).BorderBrush));
        Assert.NotEqual(ResourceColor(app, "Accent"), ColorOf(Face(inspector).BorderBrush));
        Assert.Equal(new Thickness(2), Face(inspector).BorderThickness);
        Assert.True(File.Exists(app.SaveFrame("toolbar-A-keyboard-focus")));
        var undo = app.Window.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Undo");
        var redo = app.Window.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Redo");
        Assert.False(undo.IsEffectivelyEnabled);
        Assert.False(redo.IsEffectivelyEnabled);
        foreach (var button in new[] { undo, redo })
        {
            var lamp = Assert.Single(button.GetVisualDescendants().OfType<LedFade>());
            var glyph = Assert.IsType<PathIcon>(Assert.Single(lamp.Children));
            Assert.Equal(ResourceColor(app, "Text.Disabled"), ColorOf(glyph.Foreground));
            Assert.Equal(1, lamp.Opacity, 6);
        }
        app.Press(Key.I);
        Assert.False(app.ViewModel.IsInspectorVisible);
        Assert.False(inspector.IsChecked is true);
        Assert.Contains(":focus-visible", inspector.Classes);
        Assert.Equal(ResourceColor(app, "State.FocusOnLit"), ColorOf(Face(inspector).BorderBrush));
        Assert.Equal(new Thickness(2), Face(inspector).BorderThickness);
        app.Press(Key.I);
        Assert.True(app.ViewModel.IsInspectorVisible);
        Assert.True(inspector.IsChecked is true);

        inspector.IsEnabled = false;
        app.Settle();
        Assert.False(inspector.IsEffectivelyEnabled);
        Assert.Equal(1, Assert.Single(inspector.GetVisualDescendants().OfType<LedFade>()).Opacity, 6);
        Assert.Equal(ResourceColor(app, "Text.Disabled"), ColorOf(inspector.Foreground));
        Assert.All(inspector.GetVisualDescendants().OfType<PathIcon>(), icon =>
        {
            Assert.Equal(ResourceColor(app, "Text.Disabled"), ColorOf(icon.Foreground));
            Assert.Null(icon.Effect);
        });
        Assert.True(File.Exists(app.SaveFrame("toolbar-A-disabled-checked")));
        app.Click(inspector);
        Assert.True(app.ViewModel.IsInspectorVisible);
        Assert.True(inspector.IsChecked is true);
        inspector.IsEnabled = true;
        app.Settle();

        foreach (var name in CommandTools)
        {
            var tool = Tool(app, name);
            var before = tool.IsChecked is true;
            app.Click(tool);
            Assert.Equal(!before, tool.IsChecked is true);
            app.Click(tool);
            Assert.Equal(before, tool.IsChecked is true);
        }

        var settings = app.Find<ToggleButton>("SettingsButton");
        app.Click(settings);
        Assert.True(app.Window.Settings.IsOpen);
        Assert.True(settings.IsChecked is true);
        app.Click(settings);
        Assert.False(app.Window.Settings.IsOpen);
        Assert.False(settings.IsChecked is true);
    });

    [Fact]
    public Task Enter_ActivatesEachWorkspaceToolExactlyOnce() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        ShowReferenceState(app);
        Assert.Equal(Key.Enter, Key.Return);
        foreach (var name in CommandTools.Prepend("Inspector"))
        {
            var tool = Tool(app, name);
            var wasChecked = tool.IsChecked is true;
            var clicks = 0;
            tool.Click += (_, _) => clicks++;
            Assert.True(tool.Focus(NavigationMethod.Tab));

            app.Press(Key.Enter);
            Assert.Equal(!wasChecked, tool.IsChecked is true);
            Assert.Equal(1, clicks);
            app.Press(Key.Return);
            Assert.Equal(wasChecked, tool.IsChecked is true);
            Assert.Equal(2, clicks);
            Assert.Contains("Enter", Assert.IsType<string>(ToolTip.GetTip(tool)), StringComparison.Ordinal);
            Assert.Contains("Enter", AutomationProperties.GetHelpText(tool), StringComparison.Ordinal);
        }
    });

    [Fact]
    public Task Enter_TogglesSettingsExactlyOnce_WhenTheGearHasFocus() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        var gear = app.Find<ToggleButton>("SettingsButton");
        var clicks = 0;
        gear.Click += (_, _) => clicks++;
        Assert.True(gear.Focus(NavigationMethod.Tab));
        app.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        app.Window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
        Assert.True(app.Window.Settings.IsOpen);
        Assert.Equal(1, clicks);
        Assert.True(gear.Focus(NavigationMethod.Pointer));
        Assert.True(app.Window.Settings.IsOpen);
        app.Window.KeyPress(Key.Return, RawInputModifiers.None, PhysicalKey.None, null);
        app.Window.KeyRelease(Key.Return, RawInputModifiers.None, PhysicalKey.None, null);
        app.Settle();
        Assert.False(app.Window.Settings.IsOpen);
        Assert.Equal(2, clicks);
        Assert.Contains("Enter", Assert.IsType<string>(ToolTip.GetTip(gear)), StringComparison.Ordinal);
        Assert.Contains("display", Assert.IsType<string>(ToolTip.GetTip(gear)), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Enter", AutomationProperties.GetHelpText(gear), StringComparison.Ordinal);
    });

    [Fact]
    public Task PlayheadSnap_EnterAndSpaceToggleWithoutRenamingOrPlayback() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();

        var snap = app.Find<ToggleButton>("PlayheadSnapButton");
        var tracks = app.Find<ListBox>("TrackList");
        var trackName = tracks.ContainerFromItem(app.ViewModel.SelectedTrack!)!
            .GetVisualDescendants().OfType<TextBox>().First();
        var initial = app.ViewModel.IsPlayheadSnapEnabled;
        Assert.True(snap.Focus(NavigationMethod.Tab));

        app.Press(Key.Enter);
        Assert.Equal(!initial, app.ViewModel.IsPlayheadSnapEnabled);
        Assert.False(trackName.IsFocused);

        app.Press(Key.Space);
        Assert.Equal(initial, app.ViewModel.IsPlayheadSnapEnabled);
        app.Playback.Engine.Pump();
        Assert.Equal(TransportState.Stopped, app.Playback.Engine.State);
    });

    [Fact]
    public Task ToolbarKeys_PreserveDisabledStatePlaybackShortcutsAndTrackRename() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        var inspector = Tool(app, "Inspector");
        var before = app.ViewModel.IsInspectorVisible;
        var clicks = 0;
        inspector.Click += (_, _) => clicks++;
        Assert.True(inspector.Focus(NavigationMethod.Tab));
        app.Press(Key.Enter, RawInputModifiers.Shift);
        Assert.NotEqual(before, app.ViewModel.IsInspectorVisible);
        app.Press(Key.Enter, RawInputModifiers.Shift);
        Assert.Equal(before, app.ViewModel.IsInspectorVisible);
        Assert.Equal(2, clicks);

        foreach (var name in CommandTools.Prepend("Inspector").Append("Settings"))
        {
            var tool = name == "Settings" ? app.Find<ToggleButton>("SettingsButton") : Tool(app, name);
            var wasChecked = tool.IsChecked;
            var disabledClicks = 0;
            tool.Click += (_, _) => disabledClicks++;
            Assert.True(tool.Focus(NavigationMethod.Tab));
            tool.IsEnabled = false;
            app.Press(Key.Enter);
            Assert.Equal(wasChecked, tool.IsChecked);
            Assert.Equal(0, disabledClicks);
            Assert.False(app.Window.Settings.IsOpen);
            tool.IsEnabled = true;
        }

        Assert.Equal(before, app.ViewModel.IsInspectorVisible);
        Assert.Equal(2, clicks);
        Assert.True(inspector.Focus(NavigationMethod.Tab));
        app.Press(Key.I);
        Assert.NotEqual(before, app.ViewModel.IsInspectorVisible);

        var afterShortcut = app.ViewModel.IsInspectorVisible;
        var engine = app.Playback.Engine;
        app.Press(Key.Space);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            engine.Pump();
            return engine.State == TransportState.Playing;
        }, "playback to start from a toolbar control");
        Assert.Equal(afterShortcut, app.ViewModel.IsInspectorVisible);
        app.Press(Key.Space);
        engine.Pump();
        Assert.Equal(TransportState.Stopped, engine.State);

        app.ViewModel.AddTrackCommand.Execute(null);
        app.Settle();
        var timeline = app.Find<TimelineView>("Timeline");
        Assert.True(timeline.Focus(NavigationMethod.Tab));
        app.Press(Key.Enter);
        var tracks = app.Find<ListBox>("TrackList");
        var row = tracks.ContainerFromItem(app.ViewModel.SelectedTrack!)!;
        Assert.True(row.GetVisualDescendants().OfType<TextBox>().First().IsFocused);
    });

    private static void ShowReferenceState(AppUnderTest app)
    {
        app.ViewModel.IsInspectorVisible = false;
        app.ViewModel.IsEditorVisible = true;
        app.ViewModel.Workspace.Browser.ShowCommand.Execute(null);
        app.ViewModel.Workspace.Mixer.ShowCommand.Execute(null);
        app.Settle();
    }

    private static void MoveAway(AppUnderTest app)
    {
        // The bottom-right corner is now the Browser toggle, so park the pointer mid-window instead.
        app.Window.MouseMove(new Point(app.Window.Width / 2, app.Window.Height / 2));
        app.Settle();
    }

    private static ToggleButton Tool(AppUnderTest app, string name) =>
        app.Find<ToggleButton>($"{name}Button");

    private static ContentPresenter Face(ToggleButton button) =>
        Assert.Single(button.GetVisualDescendants().OfType<ContentPresenter>());

    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static Color ResourceColor(AppUnderTest app, string name) =>
        ColorOf(Assert.IsAssignableFrom<IBrush>(app.Window.FindResource(name)));

    private static void AssertLitGlyph(AppUnderTest app, ToggleButton tool)
    {
        Assert.Equal(Colors.Transparent, ColorOf(Face(tool).Background));
        Assert.Equal(new Thickness(0), Face(tool).BorderThickness);
        var light = Assert.Single(tool.GetVisualDescendants().OfType<LedFade>());
        Assert.True(light.IsLit);
        var icon = Assert.IsType<PathIcon>(light.Children[1]);
        Assert.True(icon.IsVisible);
        Assert.Equal(ResourceColor(app, "Accent"), ColorOf(icon.Foreground));
        Assert.Null(icon.Effect);
        Assert.Equal((Color)app.Window.FindResource("Accent.Color")!, light.LightColor);
    }

    private static void AssertRenderedGlyph(AppUnderTest app, SKBitmap image, ToggleButton tool)
    {
        var face = Face(tool);
        var origin = app.InWindow(face, default);
        var accent = ResourceColor(app, "Accent");
        var litPixels = 0;
        for (var y = 2; y < face.Bounds.Height - 2; y++)
        {
            for (var x = 2; x < face.Bounds.Width - 2; x++)
            {
                if (Near(PixelAt(app, image, new Point(origin.X + x, origin.Y + y)), accent))
                {
                    litPixels++;
                }
            }
        }

        Assert.True(litPixels >= 4, "The selected glyph needs visible accent light.");
        Assert.False(Near(PixelAt(app, image, new Point(origin.X + face.Bounds.Width / 2, origin.Y + 0.5)), accent),
            "Selection must not paint an accent rim.");
    }

    private static SKColor PixelAt(AppUnderTest app, SKBitmap image, Point point)
    {
        var x = (int)(point.X * image.Width / app.Window.ClientSize.Width);
        var y = (int)(point.Y * image.Height / app.Window.ClientSize.Height);
        return image.GetPixel(x, y);
    }

    private static bool Near(SKColor actual, Color expected) =>
        Math.Abs(actual.Red - expected.R) <= 8
        && Math.Abs(actual.Green - expected.G) <= 8
        && Math.Abs(actual.Blue - expected.B) <= 8;
}
