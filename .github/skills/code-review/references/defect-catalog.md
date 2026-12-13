# Defect catalog

Only apply checks relevant to the change. Find a reachable caller or input and trace it to the failure.

| Area | Checks |
|---|---|
| Ownership and concurrency | Who constructs, publishes, reads, and retires each resource? Can an abort, stale completion, concurrent edit, or shutdown release a candidate or current resource too soon? Can a new owner observe a previous generation's output? |
| Real-time work | Look for allocation, logging, contended locks, blocking I/O, and unbounded scans or drains on live threads. Establish the bound under stalled workers and backlog, not just on the happy path. |
| Audio and MIDI | Check held notes and pedals, partial releases when buffers fill, seek/loop/Panic order, plugin failure and restart, and stale worker results. Acknowledging a publication or enqueue is not proof the destination processed it. |
| Propagation | Trace new fields and rules through validation, protocol, storage, defaults, UI state, and all host paths that should share the behavior. Confirm recorded values reflect what was applied or negotiated, not merely requested. |
| Lifecycle and failure | Check actions during start, stop, disconnect, reconfigure, and recovery. Confirm failures are visible and do not look like success. Do not infer completion from a timeout, or retry a side effect without knowing that it is safe. |
| Persisted work and input | Follow round-trips and partial failures. Check missing or invalid values at the point of use, preservation of unaffected data, and whether errors leave the last good state recoverable. |
| Platform and build | Check target-specific paths, capability detection, and the actual build or package configuration. Distinguish a software-backed test from native device evidence. |
| Tests | Verify the test exercises the changed path and would fail without the fix. For a race, prefer a deterministic barrier over a sleep. For performance, verify the measured path and negotiated settings match the claim. |
