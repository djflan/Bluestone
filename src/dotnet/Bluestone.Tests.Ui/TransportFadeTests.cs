using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Bluestone.Desktop.Controls;
using Bluestone.Domain.Projects;
using Bluestone.Domain.Time;
using Bluestone.Midi.Endpoints;
using Bluestone.Midi.Timing;
using Bluestone.Playback;
using Bluestone.Presentation;

namespace Bluestone.Tests.Ui;

/// <summary>
/// The transport's lit keys (<see cref="LedFade"/>) on a hand-run clock: on lights at once; off fades the light out over a
/// key's 60 ms, as a <see cref="SquareKey"/> does; with LED fade off or under Reduce motion off is instant; and the lit
/// and dark end states draw exactly as the single glyph styled lit or dark did.
/// </summary>
public sealed class TransportFadeTests
{
    public static TheoryData<string> Toggles => ["Loop", "Metronome", "Pre (count-in)"];

    [Theory]
    [MemberData(nameof(Toggles))]
    public Task TransportToggle_LightsAtOnce_AndFadesOutOver60Ms(string name) => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync();
        Motion(fade: true, reduce: false);
        var key = Toggle(app, name);
        var fade = FadeIn(key);
        key.IsChecked = false;
        app.Settle();
        clock.Frame(500);

        // On: lit at once, with no frame asked for.
        clock.Time = 1000;
        key.IsChecked = true;
        AssertLit(fade);
        Assert.False(fade.Lamp.IsRunning);
        Assert.Equal(AccessibilityView.Content, AutomationProperties.GetAccessibilityView(fade.Children[1]));

        // Off: the dark glyph shows at once, the lit one over it fading, eased: half the time leaves a quarter.
        key.IsChecked = false;
        Assert.True(fade.Children[0].IsVisible);
        Assert.Equal(1, fade.Children[1].Opacity);
        Assert.True(fade.Lamp.IsRunning);
        Assert.Equal(AccessibilityView.Raw, AutomationProperties.GetAccessibilityView(fade.Children[1]));
        clock.Frame(1030);
        Assert.Equal(0.25, fade.Lamp.Level(0), 6);
        Assert.Equal(0.25, fade.Children[1].Opacity);
        Assert.True(fade.Children[1].IsVisible);
        clock.Frame(1059);
        Assert.True(fade.Lamp.Level(0) > 0, "A transport key is still fading 59 ms on.");
        clock.Frame(1060);
        AssertDark(fade);
        Assert.False(fade.Lamp.IsRunning);
    });

    [Theory]
    [MemberData(nameof(Toggles))]
    public Task TransportToggle_WithLedFadeOff_OrUnderReduceMotion_GoesDarkAtOnce(string name) => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync();
        var key = Toggle(app, name);
        var fade = FadeIn(key);

        foreach (var (fades, reduce) in new[] { (false, false), (true, true), (false, true) })
        {
            Motion(fades, reduce);
            key.IsChecked = true;
            AssertLit(fade);
            key.IsChecked = false;
            AssertDark(fade);
            Assert.False(fade.Lamp.IsRunning);
        }
    });

    [Fact]
    public Task PlayStopButton_UsesOneTarget_AndStopGlyphFadesWhenPlaybackStops() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync();
        Motion(fade: true, reduce: false);
        var playStop = app.Find<ToggleButton>("PlayStopButton");
        var fade = FadeIn(playStop);
        Assert.Equal("Play", AutomationProperties.GetName(playStop));
        AssertDark(fade);

        clock.Time = 1000;
        app.ViewModel.PlayPauseCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return app.ViewModel.IsPlaying;
        }, "playback to start");
        Assert.Equal("Stop", AutomationProperties.GetName(playStop));
        AssertLit(fade);
        Assert.False(fade.Lamp.IsRunning);

        app.ViewModel.PlayPauseCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return !app.ViewModel.IsPlaying;
        }, "playback to stop");
        Assert.Equal(TransportState.Stopped, app.Playback.Engine.State);
        Assert.Equal("Play", AutomationProperties.GetName(playStop));
        Assert.True(fade.Lamp.IsRunning);
        clock.Frame(1030);
        Assert.Equal(0.25, fade.Lamp.Level(0), 6);
        clock.Frame(1060);
        AssertDark(fade);
    });

    [Fact]
    public Task TransportButtons_FocusVisibleRing_Is2Px_WhenCheckedStylesAreActive() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        var loop = app.Find<ToggleButton>("LoopButton");
        var playStop = app.Find<ToggleButton>("PlayStopButton");
        var settings = app.Find<ToggleButton>("SettingsButton");

        static ContentPresenter Face(ToggleButton button) =>
            Assert.Single(button.GetVisualDescendants().OfType<ContentPresenter>());

        void FocusWithKeyboard(Control target)
        {
            for (var i = 0; i < 80 && !target.IsFocused; i++)
            {
                app.Press(Avalonia.Input.Key.Tab);
            }

            Assert.True(target.IsFocused, $"Expected keyboard Tab focus on {target.Name ?? target.GetType().Name}.");
        }

        // Checked mode button style + focus-visible override.
        app.ViewModel.Loop.ToggleCommand.Execute(null);
        app.Settle();
        Assert.True(loop.IsChecked == true);
        Assert.True(settings.Focus(NavigationMethod.Tab));
        FocusWithKeyboard(loop);
        app.Settle();
        Assert.Contains(":focus-visible", loop.Classes);
        Assert.Equal(new Thickness(2), Face(loop).BorderThickness);

        // Checked Play/Stop style + focus-visible override.
        app.ViewModel.PlayPauseCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return app.ViewModel.IsPlaying;
        }, "playback to start for checked Play/Stop");
        Assert.True(playStop.IsChecked == true);
        Assert.True(settings.Focus(NavigationMethod.Tab));
        FocusWithKeyboard(playStop);
        app.Settle();
        Assert.Contains(":focus-visible", playStop.Classes);
        Assert.Equal(new Thickness(2), Face(playStop).BorderThickness);
    });

    [Fact]
    public Task RecordButton_BindsToRecordLampDuringCountInAndRecording_WithRedLitGlyph() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        Motion(fade: true, reduce: false);
        app.ViewModel.AddTrackCommand.Execute(null);
        app.ViewModel.Select(app.ViewModel.Tracks[0]);
        app.ViewModel.IsCountInEnabled = true;
        app.Settle();
        var record = app.Find<ToggleButton>("RecordButton");
        var fade = FadeIn(record);
        var red = (Color)Avalonia.Application.Current!.FindResource("Transport.RecordForegroundColor")!;

        Assert.False(record.IsChecked == true);
        AssertDark(fade);

        await app.ViewModel.RecordCommand.ExecuteAsync(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return app.ViewModel.IsCountingIn;
        }, "count-in to start");
        Assert.True(app.ViewModel.IsRecordLampLit);
        Assert.True(record.IsChecked == true);
        AssertLit(fade);
        Assert.Equal(red, ((ISolidColorBrush)((PathIcon)fade.Children[1]).Foreground!).Color);
        var stopGlyph = (PathIcon)FadeIn(app.Find<ToggleButton>("PlayStopButton")).Children[1];
        var neutralStop = (Color)Avalonia.Application.Current!.FindResource("Text.PrimaryColor")!;
        Assert.Equal(neutralStop, ((ISolidColorBrush)stopGlyph.Foreground!).Color);

        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return app.ViewModel.IsRecording && !app.ViewModel.IsCountingIn;
        }, "recording after count-in");
        Assert.True(app.ViewModel.IsRecordLampLit);
        Assert.True(record.IsChecked == true);
        AssertLit(fade);
        Assert.Equal(red, ((ISolidColorBrush)((PathIcon)fade.Children[1]).Foreground!).Color);
        Assert.Equal(neutralStop, ((ISolidColorBrush)stopGlyph.Foreground!).Color);

        await app.ViewModel.RecordCommand.ExecuteAsync(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return !app.ViewModel.IsRecordLampLit;
        }, "record lamp to clear");
        Assert.False(record.IsChecked == true);
    });

    [Fact]
    public Task ComputerKeyboardToggle_FadesWhenToggled() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync(
            keyboard: new ComputerKeyboardViewModel(new ComputerKeyboardProvider(SystemMonotonicClock.Instance)));
        Motion(fade: true, reduce: false);
        var key = app.Find<ToggleButton>("ComputerKeyboardButton");
        var fade = FadeIn(key);

        key.IsChecked = true;
        AssertLit(fade);
        key.IsChecked = false;
        Assert.True(fade.Lamp.IsRunning);
        clock.Frame(30);
        Assert.Equal(0.25, fade.Lamp.Level(0), 6);
        clock.Frame(60);
        AssertDark(fade);
    });

    [Fact]
    public Task InputActivityLamp_FadesOverTheLampRelease() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync();
        Motion(fade: true, reduce: false);
        var lamp = app.Find<LedFade>("InputActivityLamp");
        Assert.Equal(TimeSpan.FromMilliseconds(140), lamp.FadeDuration);

        clock.Time = 1000;
        lamp.IsLit = true;
        AssertLit(lamp);
        lamp.IsLit = false;
        clock.Frame(1070);
        Assert.Equal(0.25, lamp.Lamp.Level(0), 6);
        clock.Frame(1140);
        AssertDark(lamp);
    });

    [Fact]
    public Task InputActivityLamp_LightsInItsOwnMidiColorNotTheAccent() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        var lamp = app.Find<LedFade>("InputActivityLamp");
        var lit = Assert.Single(lamp.GetVisualDescendants().OfType<PathIcon>(), icon => icon.Classes.Contains("lit"));
        var midi = (Color)Avalonia.Application.Current!.FindResource("Transport.MidiLampColor")!;

        Assert.Equal(midi, Assert.IsAssignableFrom<ISolidColorBrush>(lit.Foreground).Color);
        Assert.NotEqual((Color)Avalonia.Application.Current!.FindResource("Accent.Color")!, midi);
    });

    // The transport's lamps and beat bars light like the meters' and keys' LEDs (LedLight's spill and bloom), each in its
    // own colour; unlit, or with the glow off, they throw none.
    [Fact]
    public Task TransportLampsAndBeatBars_ThrowLedLight_OnlyWhileLitAndTheGlowIsOn() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        var loop = FadeIn(Toggle(app, "Loop"));
        var record = FadeIn(app.Find<ToggleButton>("RecordButton"));
        var midi = app.Find<LedFade>("InputActivityLamp");
        var beat = Assert.Single(app.Find<ItemsControl>("BeatSegments").GetVisualDescendants().OfType<LedBar>(), b => b.IsLit);
        Color Token(string key) => (Color)Avalonia.Application.Current!.FindResource(key)!;
        Assert.Equal(Token("Accent.Color"), loop.LightColor);
        Assert.Equal(Token("Transport.RecordForegroundColor"), record.LightColor);
        Assert.Equal(Token("Transport.MidiLampColor"), midi.LightColor);
        Assert.Equal(Token("Transport.PlayForegroundColor"), beat.LightColor);
        // The strip the beat bars sit in must not cut their light off at its edges.
        Assert.False(app.Find<ItemsControl>("BeatSegments").ClipToBounds);

        Draw(loop);
        Assert.Null(loop.DrawnLight);
        try
        {
            app.ViewModel.Loop.ToggleCommand.Execute(null);
            midi.IsLit = true;
            app.Settle();
            foreach (var lamp in new Control[] { loop, midi, beat })
            {
                Draw(lamp);
                Assert.NotNull(lamp is LedFade fade ? fade.DrawnLight : ((LedBar)lamp).DrawnLight);
            }

            Desktop.Theme.Glow.Use(false, 1);
            Draw(loop);
            Draw(beat);
            Assert.Null(loop.DrawnLight);
            Assert.Null(beat.DrawnLight);
        }
        finally
        {
            Desktop.Theme.Glow.Use(true, 1);
        }

        static void Draw(Control lamp)
        {
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(Math.Max(1, (int)lamp.Bounds.Width), Math.Max(1, (int)lamp.Bounds.Height)));
            using var context = bitmap.CreateDrawingContext();
            lamp.Render(context);
        }
    });

    // The current beat's bar holds lit; once the count moves on, a bar fades out over three beats at the tempo, so the
    // count leaves a trail of dimming bars behind it.
    [Fact]
    public Task BeatBars_HoldTheCurrentBeat_AndLeaveAThreeBeatTrail() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync();
        Motion(fade: true, reduce: false);
        LedBar[] Bars() => [.. app.Find<ItemsControl>("BeatSegments").GetVisualDescendants().OfType<LedBar>()];
        var beat = app.Session.Project.Sequence.Ppqn.TicksPerQuarterNote;
        void SeekBeat(int index)
        {
            app.ViewModel.SeekTo(index * beat);
            app.ViewModel.OnFrame();
            app.Settle();
        }

        Assert.Equal([true, false, false, false], Bars().Select(b => b.IsLit));
        var first = Bars()[0];
        var second = Bars()[1];
        Assert.All(Bars(), bar => Assert.Equal(TimeSpan.FromMilliseconds(1500), bar.FadeDuration));
        clock.Time = 500;
        clock.Frame(1000);
        Assert.Equal(1, first.Lamp.Level(0), 6);

        clock.Time = 1000;
        SeekBeat(1);
        clock.Time = 1500;
        SeekBeat(2);
        clock.Frame(1500);
        Assert.Equal([false, false, true, false], Bars().Select(b => b.IsLit));
        Assert.Equal(1, Bars()[2].Lamp.Level(0), 6);
        Assert.True(second.Lamp.Level(0) > first.Lamp.Level(0), "The trail should dim with age.");
        Assert.InRange(first.Lamp.Level(0), 0.05, 0.95);
        clock.Frame(2500);
        Assert.Equal(0, first.Lamp.Level(0), 6);
        Assert.InRange(second.Lamp.Level(0), 0.01, 0.5);
        clock.Frame(3000);
        Assert.Equal(0, second.Lamp.Level(0), 6);
        Assert.Equal(1, Bars()[2].Lamp.Level(0), 6);

        // The trail stays three beats long at any tempo.
        app.ViewModel.CommitTempo("60");
        app.ViewModel.OnFrame();
        app.Settle();
        Assert.All(Bars(), bar => Assert.Equal(TimeSpan.FromMilliseconds(3000), bar.FadeDuration));

        // Flash (Settings ▸ Display ▸ Beat lamps): while rolling, each bar flashes on its beat and fades at once.
        app.ViewModel.Display.BeatLamps = BeatLampStyle.Flash;
        app.Settle();
        Assert.All(Bars(), bar => Assert.Equal(MainViewModel.TransportBeatFlashFade, bar.FadeDuration));
        Assert.All(Bars(), bar => Assert.False(bar.IsMomentary));
        clock.Time = 10_000;
        app.ViewModel.PlayPauseCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return app.ViewModel.IsTransportRolling;
        }, "playback to start");
        Assert.All(Bars(), bar => Assert.True(bar.IsMomentary));
        clock.Frame(10_000);
        var current = Assert.Single(Bars(), bar => bar.IsLit);
        Assert.Equal(1, current.Lamp.Level(0), 6);
        clock.Frame(10_450);
        Assert.Equal(0, current.Lamp.Level(0), 6);
        app.ViewModel.PlayPauseCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return !app.ViewModel.IsTransportRolling;
        }, "playback to stop");
        Assert.All(Bars(), bar => Assert.False(bar.IsMomentary));
        Assert.Equal(1, current.Lamp.Level(0), 6);

        foreach (var (fade, reduce) in new[] { (false, false), (true, true) })
        {
            Motion(fade, reduce);
            current.IsLit = false;
            current.IsMomentary = true;
            current.IsLit = true;
            Assert.Equal(1, current.Lamp.Level(0), 6);
            current.IsLit = false;
            current.IsMomentary = false;
        }

        Motion(fade: true, reduce: false);
        app.ViewModel.CommitMeter("1/4");
        app.ViewModel.SeekTo(0);
        app.ViewModel.OnFrame();
        app.Settle();
        clock.Time = 20_000;
        app.ViewModel.PlayPauseCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return app.ViewModel.IsTransportRolling;
        }, "playback to start in a one-beat meter");
        var singleBeat = Assert.Single(Bars());
        Assert.True(singleBeat.IsLit);
        Assert.Equal(1, singleBeat.Lamp.Level(0), 6);
        var quarterNoteTicks = app.Session.Project.Sequence.Ppqn.TicksPerQuarterNote;
        app.ViewModel.SeekTo(quarterNoteTicks);
        app.ViewModel.OnFrame();
        app.Settle();
        Assert.True(singleBeat.IsLit);
        Assert.Equal(1, singleBeat.Lamp.Level(0), 6);
        clock.Frame(20_450);
        Assert.Equal(0, singleBeat.Lamp.Level(0), 6);
        app.ViewModel.SeekTo(0);
        app.ViewModel.OnFrame();
        app.Settle();
        Assert.Equal(1, singleBeat.Lamp.Level(0), 6);
    });

    [Fact]
    public Task BeatBars_FlashAgainWhenAShortLoopWrapsBetweenFrames() => HeadlessApp.RunAsync(async () =>
    {
        using var ledClock = new ManualLedClock();
        var playbackClock = new VirtualClock(TimeSpan.FromSeconds(5));
        await using var app = await AppUnderTest.OpenAsync(clock: playbackClock);
        Motion(fade: true, reduce: false);
        app.ViewModel.Display.BeatLamps = BeatLampStyle.Flash;
        var loopTicks = app.Session.Project.Sequence.Ppqn.TicksPerQuarterNote / 20;
        app.ViewModel.Loop.SetRange(new TickRange(Tick.Zero, new Tick(loopTicks)), enable: true);

        ledClock.Time = 1000;
        await app.ViewModel.PlayPauseCommand.ExecuteAsync(null);
        app.Playback.Engine.Pump();
        app.ViewModel.OnFrame();
        app.Settle();

        var beat = Assert.Single(app.Find<ItemsControl>("BeatSegments").GetVisualDescendants().OfType<LedBar>(), bar => bar.IsLit);
        Assert.True(beat.IsMomentary);
        Assert.Equal(1, beat.Lamp.Level(0), 6);
        ledClock.Frame(1450);
        Assert.Equal(0, beat.Lamp.Level(0), 6);
        var position = app.Playback.Engine.Position;

        playbackClock.Advance(TimeSpan.FromMilliseconds(50));
        app.Playback.Engine.Pump();
        Assert.Equal(2, app.Playback.Engine.LoopWraps);
        Assert.Equal(position, app.Playback.Engine.Position);
        app.ViewModel.OnFrame();
        app.Settle();

        Assert.Equal(1, beat.Lamp.Level(0), 6);
        ledClock.Frame(1900);
        Assert.Equal(0, beat.Lamp.Level(0), 6);
    });

    // Go to start sits just left of Play; a click lights it at once and it holds the light a moment after release.
    [Fact]
    public Task GoToStart_SitsLeftOfPlay_AndFlashesLitWhenClicked() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync();
        Motion(fade: true, reduce: false);
        var start = AppUnderTest.Within<Button>(app.Find<Border>("TransportBar"), b => AutomationProperties.GetName(b) == "Go to start");
        var play = app.Find<ToggleButton>("PlayStopButton");
        var group = Assert.IsType<StackPanel>(play.Parent);
        Assert.Equal(group.Children.IndexOf(play) - 1, group.Children.IndexOf(start));
        Assert.True(app.InWindow(start, default).X < app.InWindow(play, default).X);

        var fade = FadeIn(start);
        Assert.Equal(TimeSpan.FromMilliseconds(300), fade.FadeDuration);
        AssertDark(fade);
        var centre = app.InWindow(start, new Point(start.Bounds.Width / 2, start.Bounds.Height / 2));
        clock.Time = 1000;
        app.Window.MouseDown(centre, MouseButton.Left);
        AssertLit(fade);
        app.Window.MouseUp(centre, MouseButton.Left);
        clock.Frame(1150);
        Assert.True(fade.Children[1].IsVisible);
        Assert.Equal(0.25, fade.Lamp.Level(0), 6);
        clock.Frame(1300);
        AssertDark(fade);
    });

    // Panic is a centered warning lamp set apart from the MIDI lamp by a hairline: unlit at rest like every lamp, and every firing (button or shortcut) flashes it lit.
    [Fact]
    public Task PanicLamp_SitsBesideTheMidiLamp_AndFlashesWhenPanicFires() => HeadlessApp.RunAsync(async () =>
    {
        using var clock = new ManualLedClock();
        await using var app = await AppUnderTest.OpenAsync();
        Motion(fade: true, reduce: false);
        var panic = app.Find<Button>("PanicButton");
        var midi = app.Find<Border>("InputActivity");
        var row = Assert.IsType<StackPanel>(panic.Parent);
        var divider = app.Find<Border>("PanicDivider");
        Assert.Equal(row.Children.IndexOf(midi) + 1, row.Children.IndexOf(divider));
        Assert.Equal(row.Children.IndexOf(divider) + 1, row.Children.IndexOf(panic));

        var fade = FadeIn(panic);
        Assert.Equal(TimeSpan.FromMilliseconds(600), fade.FadeDuration);
        var idle = Assert.IsAssignableFrom<ISolidColorBrush>(((PathIcon)fade.Children[0]).Foreground).Color;
        Assert.Equal((Color)Avalonia.Application.Current!.FindResource("Text.MutedColor")!, idle);
        Assert.Equal(24, midi.Bounds.Width);
        Assert.True(panic.Bounds.Width >= 24, "Panic keeps a full-size hit target.");
        var midiRight = app.InWindow(midi, new Point(midi.Bounds.Width, 0)).X;
        var panicLeft = app.InWindow(panic, default).X;
        var dividerX = app.InWindow(divider, new Point(divider.Bounds.Width / 2, 0)).X;
        Assert.True(midiRight < dividerX && dividerX < panicLeft, "A hairline separates Panic from the MIDI lamp.");
        Assert.InRange(panicLeft - midiRight, 4, 16);
        var glyph = (PathIcon)fade.Children[0];
        var glyphCentre = app.InWindow(glyph, new Point(glyph.Bounds.Width / 2, glyph.Bounds.Height / 2));
        var panicCentre = app.InWindow(panic, new Point(panic.Bounds.Width / 2, panic.Bounds.Height / 2));
        Assert.Equal(panicCentre.X, glyphCentre.X, 0.5);
        Assert.Equal(panicCentre.Y, glyphCentre.Y, 0.5);
        AssertDark(fade);

        clock.Time = 1000;
        app.ViewModel.PanicCommand.Execute(null);
        Assert.True(fade.Children[1].IsVisible);
        Assert.Equal(1, fade.Lamp.Level(0));
        clock.Frame(1300);
        Assert.Equal(0.25, fade.Lamp.Level(0), 6);
        clock.Frame(1600);
        AssertDark(fade);

        foreach (var (fadeMotion, reduceMotion) in new[] { (false, false), (true, true) })
        {
            Motion(fadeMotion, reduceMotion);
            app.ViewModel.PanicCommand.Execute(null);
            AssertLit(fade);
            await AppUnderTest.WaitUntilAsync(() => !fade.Lamp.Target(0), "the no-motion Panic hold to end");
            AssertDark(fade);
        }
    });

    [Fact]
    public Task TransportButtons_AreUnframedLamps_IdleLitAndDisabled() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        var bar = app.Find<Border>("TransportBar");

        void AssertUnframed(string state)
        {
            app.Settle();
            var buttons = bar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
            Assert.NotEmpty(buttons);
            Assert.All(buttons, button =>
            {
                var face = Assert.Single(button.GetVisualDescendants().OfType<ContentPresenter>(), p => p.Name == "PART_ContentPresenter");
                var name = button.Name ?? AutomationProperties.GetName(button);
                Assert.True(face.BorderThickness == default, $"{name} has an outline while {state}.");
                Assert.True(face.Background is null or ISolidColorBrush { Color.A: 0 }, $"{name} has a fill while {state}.");
            });
            Assert.All(bar.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("transportChip")),
                chip => Assert.True(chip.BorderThickness == default && chip.Background is null or ISolidColorBrush { Color.A: 0 }, $"A lamp chip is framed while {state}."));
        }

        AssertUnframed("idle");
        app.ViewModel.Loop.ToggleCommand.Execute(null);
        app.ViewModel.ToggleCountInCommand.Execute(null);
        app.ViewModel.Keyboard?.ToggleCommand.Execute(null);
        app.ViewModel.PlayPauseCommand.Execute(null);
        await AppUnderTest.WaitUntilAsync(() =>
        {
            app.Playback.Engine.Pump();
            app.Settle();
            return app.ViewModel.IsPlaying;
        }, "playback to start for lit transport lamps");
        Assert.True(app.Find<ToggleButton>("PlayStopButton").IsChecked == true && app.Find<ToggleButton>("LoopButton").IsChecked == true);
        AssertUnframed("lit");
    });

    private static readonly bool[] OffOnOff = [false, true, false];

    public static TheoryData<string> Faces => ["play", "record", "cycle", "mode text"];

    [Theory]
    [MemberData(nameof(Faces))]
    public Task LayeredKey_DrawsItsEndStatesExactlyAsTheSingleGlyphDid(string classes) => HeadlessApp.RunAsync(() =>
    {
        using var clock = new ManualLedClock();
        var layered = Key(classes, layered: true);
        var single = Key(classes, layered: false);
        var window = new Window
        {
            Width = 120,
            Height = 60,
            Background = Brushes.Black,
            Content = new GutterPanel { Classes = { "transport" }, Child = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { layered, single } } },
        };

        // The glyph as it was styled before the fade: lit by the checked key, with the same glow.
        window.Styles.Add(Legacy());
        window.Show();
        try
        {
            // Dark, lit, then dark again after a full fade.
            foreach (var on in OffOnOff)
            {
                clock.Time += 1000;
                layered.IsChecked = on;
                single.IsChecked = on;
                clock.Frame(clock.Time + 60);
                var pixels = Pixels(window);
                Assert.Equal(Crop(pixels, window, single), Crop(pixels, window, layered));
            }
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static void Motion(bool fade, bool reduce)
    {
        LedMotion.Fade = fade;
        LedMotion.ReduceMotion = reduce;
    }

    private static ToggleButton Toggle(AppUnderTest app, string name)
    {
        return AppUnderTest.Within<ToggleButton>(app.Find<Border>("TransportBar"), b => AutomationProperties.GetName(b) == name);
    }

    private static LedFade FadeIn(Control key)
    {
        var fade = key.GetVisualDescendants().OfType<LedFade>().Single();
        Assert.Equal(2, fade.Children.Count);
        Assert.Contains("lit", fade.Children[1].Classes);
        return fade;
    }

    private static void AssertLit(LedFade fade)
    {
        Assert.Equal(LedLevels.Steps, fade.Lamp.Step(0));
        Assert.False(fade.Children[0].IsVisible);
        Assert.True(fade.Children[1].IsVisible);
        Assert.Equal(1, fade.Children[1].Opacity);
    }

    private static void AssertDark(LedFade fade)
    {
        Assert.Equal(0, fade.Lamp.Level(0));
        Assert.True(fade.Children[0].IsVisible);
        Assert.False(fade.Children[1].IsVisible);
    }

    private static ToggleButton Key(string classes, bool layered)
    {
        var key = new ToggleButton();
        key.Classes.AddRange(classes.Split(' '));
        if (!layered)
        {
            key.Classes.Add("legacy");
            key.Content = Glyph(classes, lit: false);
            return key;
        }

        var fade = new LedFade { Children = { Glyph(classes, lit: false), Glyph(classes, lit: true) } };
        fade.Bind(LedFade.IsLitProperty, new Binding(nameof(ToggleButton.IsChecked)) { Source = key });
        key.Content = fade;
        return key;
    }

    private static Control Glyph(string classes, bool lit)
    {
        Control glyph = classes switch
        {
            "play" => new PathIcon { Data = Icon("Icon.Play"), Width = 14, Height = 14 },
            "record" => new PathIcon { Data = Icon("Icon.Record"), Width = 13, Height = 13 },
            "cycle" => new PathIcon { Classes = { "stroke" }, Data = Icon("Icon.Cycle"), Width = 17, Height = 17 },
            _ => new TextBlock { Text = "Pre" },
        };
        if (lit)
        {
            glyph.Classes.Add("lit");
        }

        return glyph;
    }

    private static Geometry Icon(string key) =>
        (Geometry)Avalonia.Application.Current!.FindResource(key)!;

    private static Styles Legacy()
    {
        var accent = (Color)Avalonia.Application.Current!.FindResource("Accent.Color")!;
        var red = (Color)Avalonia.Application.Current!.FindResource("Transport.RecordForegroundColor")!;
        Style Glow(Func<Selector?, Selector> selector, Color color, double opacity) => new(selector)
        {
            Setters = { new Setter(Visual.EffectProperty, new DropShadowEffect { Color = color, BlurRadius = 8, OffsetX = 0, OffsetY = 0, Opacity = opacity }) },
        };

        return
        [
            Glow(s => s.OfType<ToggleButton>().Class("legacy").Class(":checked").Descendant().OfType<PathIcon>(), accent, 0.55),
            Glow(s => s.OfType<ToggleButton>().Class("legacy").Class("record").Class(":checked").Descendant().OfType<PathIcon>(), red, 0.6),
            Glow(s => s.OfType<ToggleButton>().Class("legacy").Class("text").Class(":checked").Descendant().OfType<TextBlock>(), accent, 0.55),
        ];
    }

    private static byte[] Pixels(Window window)
    {
        window.UpdateLayout();
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
        var size = frame.PixelSize;
        var pixels = new byte[size.Width * 4 * size.Height];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            frame.CopyPixels(new PixelRect(size), handle.AddrOfPinnedObject(), pixels.Length, size.Width * 4);
        }
        finally
        {
            handle.Free();
        }

        return pixels;
    }

    private static byte[] Crop(byte[] pixels, Window window, Control control)
    {
        var at = control.TranslatePoint(default, window)!.Value;
        var x = (int)Math.Round(at.X);
        var y = (int)Math.Round(at.Y);
        var width = (int)Math.Round(control.Bounds.Width);
        var height = (int)Math.Round(control.Bounds.Height);
        var stride = (int)window.Width * 4;
        var crop = new byte[width * 4 * height];
        for (var row = 0; row < height; row++)
        {
            Array.Copy(pixels, ((y + row) * stride) + (x * 4), crop, row * width * 4, width * 4);
        }

        return crop;
    }
}
