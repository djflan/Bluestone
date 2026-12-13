using Bluestone.Audio;
using Bluestone.Audio.Plugins;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Tests.Unit.Audio;

public sealed class LiveSourceSetTests
{
    private static readonly AudioRenderContext Context = new(64, 48_000, false, 0, false);

    [Fact]
    public void EverySource_IsRendered_AndARemovedOne_ReleasesAtTheNextBlock()
    {
        var set = new LiveSourceSet();
        var a = new FakeSource(60);
        var b = new FakeSource(64);
        set.Add(a);
        set.Add(b);
        set.Add(a);
        var events = new PluginEvent[16];

        Assert.Equal(2, set.Render(Context, events));
        Assert.Equal([60, 64], events[..2].Select(e => (int)e.Data1));

        set.Remove(a);
        var count = set.Render(Context, events);

        Assert.Equal(1, set.Count);
        Assert.Equal([(PluginEventKind.NoteOff, 60), (PluginEventKind.NoteOn, 64)], events[..count].Select(e => (e.Kind, (int)e.Data1)));
        Assert.Equal(1, a.Releases);
        Assert.Equal(0, b.Releases);
    }

    [Fact]
    public void Release_ReleasesEverySourceItRendered()
    {
        var set = new LiveSourceSet();
        var a = new FakeSource(60);
        var b = new FakeSource(64);
        set.Add(a);
        set.Add(b);
        var events = new PluginEvent[16];
        set.Render(Context, events);

        Assert.Equal(2, set.Release(events));
        Assert.Equal((1, 1), (a.Releases, b.Releases));
    }

    [Fact]
    public void Removal_KeepsItsBindingUntilPendingReleaseEventsDrain()
    {
        var set = new LiveSourceSet();
        var retiring = new PendingReleaseSource(60);
        var next = new FakeSource(64);
        set.Add(retiring);
        var events = new PluginEvent[2];
        set.Render(Context, events);

        var fence = set.RemoveAndTrack(retiring);
        set.Add(next);

        Assert.Equal(0, set.Render(Context, []));
        Assert.False(fence.IsComplete);
        Assert.Equal(1, retiring.Releases);
        Assert.Equal(0, next.Renders);

        var count = set.Render(Context, events);
        Assert.True(fence.IsComplete);
        Assert.Equal(2, retiring.Releases);
        Assert.Equal(1, next.Renders);
        Assert.Equal([(PluginEventKind.NoteOff, 60), (PluginEventKind.NoteOn, 64)],
            events[..count].Select(e => (e.Kind, (int)e.Data1)));
    }

    [Fact]
    public void PendingRemoval_DoesNotPauseAnUnchangedSource()
    {
        var set = new LiveSourceSet();
        var retiring = new AcknowledgedReleaseSource(60);
        var retained = new FakeSource(64);
        var events = new PluginEvent[4];
        set.Add(retiring);
        set.Add(retained);
        set.Render(Context, events);

        var fence = set.RemoveAndTrack(retiring);
        var count = set.Render(Context, events);

        Assert.False(fence.IsComplete);
        Assert.Equal(2, retained.Renders);
        Assert.Equal((PluginEventKind.NoteOn, 64), (events[count - 1].Kind, (int)events[count - 1].Data1));

        retiring.Acknowledge();
        count = set.Render(Context, events);

        Assert.True(fence.IsComplete);
        Assert.Equal(3, retained.Renders);
        Assert.Contains(events[..count], e => e.Kind == PluginEventKind.NoteOff && e.Data1 == 60);
    }

    [Fact]
    public void PendingRemoval_RendersTheCurrentWrapperForARetainedIdentity()
    {
        var set = new LiveSourceSet();
        var retiring = new AcknowledgedReleaseSource(60);
        var oldWrapper = new FakeSource(61);
        var currentWrapper = new FakeSource(62);
        var identity = new FakeSource(63);
        var active = new LiveSourceSet.Selection(
            [retiring, oldWrapper], 1, [retiring, identity], [retiring, identity]);
        var current = new LiveSourceSet.Selection([currentWrapper], 2, [identity], [identity]);
        var events = new PluginEvent[4];
        set.Render(active, Context, events);

        var count = set.Render(current, Context, events);

        Assert.Equal(1, oldWrapper.Renders);
        Assert.Equal(1, currentWrapper.Renders);
        Assert.Equal((PluginEventKind.NoteOn, 62), (events[count - 1].Kind, (int)events[count - 1].Data1));
    }

    [Fact]
    public void Rendering_AllocatesNothing()
    {
        var set = new LiveSourceSet();
        var source = new FakeSource(60);
        set.Add(source);
        set.Add(new FakeSource(64));
        var events = new PluginEvent[16];
        set.Render(Context, events);

        Assert.Equal(0, Allocations.InSteadyState(() => set.Render(Context, events), 100));

        set.Remove(source);
        Assert.Equal(0, Allocations.InSteadyState(() => set.Render(Context, events), 100));
    }

    // Puts out a note-on for its note every block; a release is one note-off.
    private sealed class FakeSource(int note) : ILiveEventSource
    {
        public int Releases { get; private set; }

        public int Renders { get; private set; }

        public int Render(in AudioRenderContext context, Span<PluginEvent> events)
        {
            Renders++;
            events[0] = PluginEvent.NoteOn(0, 0, note, 100);
            return 1;
        }

        public int Release(Span<PluginEvent> events)
        {
            Releases++;
            events[0] = PluginEvent.NoteOff(0, 0, note);
            return 1;
        }
    }

    private sealed class PendingReleaseSource(int note) : ILiveEventSource, LiveSourceSet.IReleaseProgress
    {
        public int Releases { get; private set; }

        public int Renders { get; private set; }

        public bool ReleasePending { get; private set; }

        public int Render(in AudioRenderContext context, Span<PluginEvent> events)
        {
            Renders++;
            events[0] = PluginEvent.NoteOn(0, 0, note, 100);
            return 1;
        }

        public int Release(Span<PluginEvent> events)
        {
            Releases++;
            if (Releases == 1)
            {
                ReleasePending = true;
                return 0;
            }

            ReleasePending = false;
            events[0] = PluginEvent.NoteOff(0, 0, note);
            return 1;
        }
    }

    private sealed class AcknowledgedReleaseSource(int note) : ILiveEventSource, LiveSourceSet.IReleaseProgress
    {
        private bool _acknowledged;

        public bool ReleasePending { get; private set; }

        public int Render(in AudioRenderContext context, Span<PluginEvent> events)
        {
            events[0] = PluginEvent.NoteOn(0, 0, note, 100);
            return 1;
        }

        public int Release(Span<PluginEvent> events)
        {
            if (!_acknowledged)
            {
                ReleasePending = true;
                return 0;
            }

            ReleasePending = false;
            events[0] = PluginEvent.NoteOff(0, 0, note);
            return 1;
        }

        public void Acknowledge() => _acknowledged = true;
    }
}
