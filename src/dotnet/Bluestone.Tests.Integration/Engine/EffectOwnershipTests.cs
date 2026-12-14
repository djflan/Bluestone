using Bluestone.Audio;
using Bluestone.Engine;
using Bluestone.Plugins;
using Bluestone.Plugins.Protocol.Exchange;

namespace Bluestone.Tests.Integration.Engine;

/// <summary>
/// ADR 0057 P2b-1 (#212): a plugin MIDI effect can pass between a track's live route and the engine's graph. Each owner
/// queues for the exchange and drives it only after the owners ahead of it let go, so the exchange never has two
/// drivers and neither side is refused.
/// </summary>
public sealed class EffectOwnershipTests
{
    [Fact]
    public void AnEffectPassesBetweenARouteAndTheGraph_InTurn_WithOneDriverAtATime()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var registry = new PluginRegistry(restarted: false);
            var shape = new ExchangeOptions(64, 0, 0);
            var path = Path.Combine(folder.FullName, "effect.bsx");
            using var worker = WorkerBlockExchange.Create(path, shape, 1);
            var link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape));
            var effect = Guid.NewGuid();

            var route = registry.Acquire(effect, new PluginRegistry.Driver(1, null), "Effect", link, []);
            var graph = registry.Acquire(effect, default, "Effect", link, []);
            var nextGraph = registry.Acquire(effect, default, "Effect", link, []);
            Assert.Same(route.Instance, graph.Instance);
            Assert.True(route.CanActivate);
            Assert.False(graph.CanActivate);

            // The route lets go after its releases: every graph lease shares the graph's turn.
            route.Dispose();
            Assert.True(graph.CanActivate);
            Assert.True(nextGraph.CanActivate);

            // Back to a route: it waits for the graph's last lease.
            using var nextRoute = registry.Acquire(effect, new PluginRegistry.Driver(2, null), "Effect", link, []);
            Assert.False(nextRoute.CanActivate);
            graph.Dispose();
            Assert.False(nextRoute.CanActivate);
            nextGraph.Dispose();
            Assert.True(nextRoute.CanActivate);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void AGraphLeaseQueuedBehindARoute_DoesNotShareAnEarlierGraphsTurn()
    {
        // [G1, R, G2]: G2 must wait for R, never drive beside G1 and then lose its turn to R mid-render.
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var registry = new PluginRegistry(restarted: false);
            var shape = new ExchangeOptions(64, 0, 0);
            var path = Path.Combine(folder.FullName, "effect.bsx");
            using var worker = WorkerBlockExchange.Create(path, shape, 1);
            var link = new DescribedPluginLink(shape, 1, TimeSpan.Zero, false, 0, new PluginDataPlane(path, 1, shape));
            var effect = Guid.NewGuid();

            var first = registry.Acquire(effect, default, "Effect", link, []);
            var route = registry.Acquire(effect, new PluginRegistry.Driver(1, null), "Effect", link, []);
            using var later = registry.Acquire(effect, default, "Effect", link, []);
            Assert.True(first.CanActivate);
            Assert.False(route.CanActivate);
            Assert.False(later.CanActivate);

            first.Dispose();
            Assert.True(route.CanActivate);
            Assert.False(later.CanActivate);

            route.Dispose();
            Assert.True(later.CanActivate);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
