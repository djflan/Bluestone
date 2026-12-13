---
applyTo: "src/dotnet/Bluestone.Engine/EngineRoute.cs,src/dotnet/Bluestone.Engine/EnginePluginStage.cs,src/dotnet/Bluestone.Engine/MidiEngine.cs,src/dotnet/Bluestone.Audio/Plugins/LiveSourceSet.cs,src/dotnet/Bluestone.Audio/Plugins/SourceEventInbox.cs,src/dotnet/Bluestone.Tests.Integration/Engine/PluginLeaseTests.cs"
---
# Transitional engine route code (epic #208)

These files implement the engine's legacy live route tables and the hand-off between routes and the audio graph. Under
[epic #208](https://github.com/djflan/Bluestone/issues/208) and [ADR 0057](../../docs/adr/0057-single-engine-graph.md),
they are **transitional**. Each P2b story removes the route paths it moves into the single engine graph, and P2c (#215)
deletes what remains. `MidiEngine`'s output lease and close lifecycle moves into the MIDI-out sink in P2b-3 (#214).

When reviewing or changing these files:
- Report and fix real-time safety (allocation, locks, logging, unbounded waits), concurrency, resource ownership or
  lifetime, stuck or lost note and pedal releases, and data loss. These are mandatory even in transitional code.
- Keep fixes minimal. Do not generalize, optimize, refactor, or harden these paths beyond what such a defect needs, and
  do not add hand-offs between route and graph for route kinds that a story is moving into the graph.
- Treat other improvements as out of scope. Say which later story (P2b-1 #212, P2b-2 #213, P2b-3 #214, P2c #215)
  makes the concern moot.
- Tests here that depend on `SetRoute`, `EngineRoute`, or route handles are deleted or rewritten as graph tests in P2c.
  Do not extend them; new behavior is tested at graph or observable boundaries.
