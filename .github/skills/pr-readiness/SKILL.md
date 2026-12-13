---
name: pr-readiness
description: 'Self-assessment that decides whether a change is ready for a pull request. Use before opening or updating a non-trivial PR and apply the proportional directional, material, or routine evidence gate to every user-facing UI PR. Use when asked "is this ready for a PR", "self-review", or "pre-PR check". Catches what reviewers otherwise find one round at a time.'
---

# PR readiness

Run this before opening or updating a non-trivial pull request, and again before pushing a large follow-up.
For EVERY user-facing UI change, the proportional UI evidence gate in step 8 is mandatory even when other readiness
steps may be skipped. Directional and material work require user decisions; routine corrections require visual
evidence and internal review without an automatic user stop. Its job is to find in one pass what review would
otherwise find over several rounds. Apply the finding criteria below before opening the PR.

**Non-trivial** means any of: new or changed behavior, a changed default, threads/locks/async, process or device
lifecycle, IPC, timing or performance claims, or more than a few files. Non-UI typos, comment fixes, and dependency
bumps can skip it when none of those criteria apply. User-facing UI changes never skip the applicable step 8 evidence
gate.

## Procedure

Apply the steps the change actually touches: a step about lifecycle, concurrency, or timing is skipped when the change
has none. Write the findings down (in the session, not the repository). Fix what this change caused, missed acceptance
checks, and floor items (`.github/skills/team/references/governance.md`, "The floor"); record other real defects as
known limitations and drop speculative ones. Report the outcome in the PR's Verification section.

### 1. Diff review

1. Read the whole diff against the merge base (`git --no-pager diff origin/<base>...HEAD`, where `<base>` is the PR's
   target branch: `main`, or an epic integration branch), not just the last commit.
2. Run the `code-review` agent on the branch diff and fix the findings this change caused. (Under `/team`, Grace's risk-proportional
   review is this review; see `.github/skills/team/references/modes/build.md`.) If it raises a class of problem (a
   race, an unhandled state), go to step 3 for the whole class.
3. Look for leftovers: temporary CI changes, debug output, environment switches added for experiments, TODOs, files
   that should be gitignored.

### 2. Promises made earlier

- Collect every "not done", "risky", or "known limitation" note from this work: agent reports, ADR sections, commit
  messages, your own notes.
- Each must be fixed in this PR, or still true and written down in the PR and the docs. **Never switch a default
  on, or remove a fallback, while a related risk is open.**
- Anything deferred or not built (requested, designed, mocked up, or promised, but not delivered) goes in two places:
  the PR body's limitations and the "Unresolved implementation backlog" in `docs/engineering-handoff.md`. A note only
  in a session log or agent report does not count.

### 3. States × actions

When the change touches anything with a lifecycle (a process, device, connection, stream, or recording), write the
table before you trust the code:

| | each user action or command (start, stop, record, punch in, change settings, quit) |
|---|---|
| each state (starting, ready, restarting, failed, disconnected, reconfigured, closing) | what must happen |

Also go through each transition that happens *during* an action (the connection drops mid-start, Stop arrives while
a start waits, the stream changes while a graph loads). For every cell:
- the outcome must be defined: it either waits, fails with a message, or is ignored on purpose;
- nothing may be silently dropped;
- the UI state (indicators, enabled commands) must match the real state.

Add a test for each non-obvious cell. When one cell turns out to be wrong, re-check the whole row and column; don't fix
just that cell.

### 4. Concurrency

For each new lock, flag, counter, or async wait:
- Which threads read and write it? Is check-then-act atomic with whatever can invalidate it?
- Does any UI-thread path block on another process or device? It must not.
- On a real-time thread, does anything allocate, take a contended lock, log, or yield? Waits there must be bounded.
- Can an event fire before its subscriber is ready, or after it has gone?

### 5. Claims match evidence

For every number or guarantee in the README, docs, ADRs, PR body, and user-facing messages:
- name the probe or test that shows it and what that metric actually measures (dispatch versus arrival; added latency
  versus total; which input path, device, buffer, and platform);
- word the claim to match exactly what was measured, and say what was not;
- user-facing messages promise only what the code guarantees ("recording ended", not "the take was kept" if it may not
  have been).

### 6. Tests that prove it

- Every changed behavior has a test that fails without the change.
- Timing-sensitive tests must survive a busy 2–3 core CI runner. Judge by the best case or a bounded median, never by
  one wall-clock sample. Allocation tests must tolerate one-time runtime work. Make them robust by design; don't run
  local stress or load loops unless the change touches a timing or real-time path. Preserve unrelated flaky tests
  and their assertions. If one fails a required local gate, apply step 7.
- Tests that need hardware, devices, or installed plugins skip with a reason.

### 7. Risk-appropriate repository gates

Choose the smallest gate set that proves the changed surface and record each command with its result. A selected
gate is mandatory evidence for the platform or claim it validates. A Tier 1 failure blocks affected Tier 1 shipping;
a shared quality failure or engineering-floor issue blocks any affected artifact or capability on every tier. A
Tier 2 Linux failure stays visible and actionable and ordinarily blocks
only the affected Linux artifact or claim, not unrelated Tier 1 shipping. Apply the maintainer-approved
[pre-existing local test exception](../team/references/governance.md#pre-existing-local-test-failure) only to
qualifying pre-existing local test failures. Tier 3 checks are optional unless needed to assess a shared defect or
an engineering-floor concern.

- **Docs-only:** no build or test gate.
- **Appearance-only, localized UI** (no behavior, binding, build graph, native, dependency, or generated-code change):
  run `dotnet build src/dotnet/Bluestone.Desktop/Bluestone.Desktop.csproj -c Release` and inspect the affected element
  in the running app at the relevant size and state. Run a focused UI test only when one covers the changed rendering
  contract. If the diff includes added, modified or renamed `.cs` files still present at the head, also run
  `dotnet format Bluestone.slnx --verify-no-changes --include <paths>` from `src/dotnet/`. Pass each changed C#
  path relative to that directory as a separate argument. Skip this command when the list is empty.
- **Behavioral .NET or broad code change:** run the full .NET gates:

```sh
dotnet build src/dotnet/Bluestone.slnx -c Release          # warnings are errors
dotnet format src/dotnet/Bluestone.slnx --verify-no-changes
dotnet test -c Release --project src/dotnet/Bluestone.Tests.Unit
dotnet test -c Release --project src/dotnet/Bluestone.Tests.Integration
dotnet test -c Release --project src/dotnet/Bluestone.Tests.Ui
```

- **Rust changed:** in `src/native/`, run `cargo fmt --check`, `cargo clippy --all-targets -- -D warnings` and
  `cargo test`.
- **Engine changed:** `dotnet publish src/dotnet/Bluestone.Engine -c Release -r <rid>` with no trim or AOT warnings,
  and `--check-allocations` reports 0 bytes.
- **Timing or real-time path changed:** run the relevant probes from `docs/hardware-test-plan.md` with nothing else
  running on the machine.
- **User-facing behavioral change:** launch the app and try the workflow. Directional and material UI use compact and
  normal sizes; a routine cosmetic change may inspect only the affected state and size unless its acceptance criteria
  require more.

### 8. Docs and PR body

- **Docs:** update ADRs, `docs/architecture.md`, `docs/engineering-handoff.md`, the roadmap, and the README wherever
  the change alters what they say. Search for stale wording such as "opt-in", "to be built", or old numbers.
- **PR body:** use `.github/pull_request_template.md` and keep its headings and checklist. List each command with
  its result. Say what was verified on hardware and what was simulated. Add the version token to the title only when
  asked.
- **User-facing UI evidence:** use the canonical tiers in
  `.github/skills/team/references/governance.md`. The PR records the tier and attaches its evidence beside supplied
  references. Directional UI includes 2-4 rendered directions, the user's pick, final compact and normal screenshots,
  comparisons, and final approval. Material UI includes the rendered proposal, final compact and normal screenshots,
  comparisons, and final approval; alternatives are required only for a meaningful choice. Routine UI includes
  appropriate before/after or final screenshots and internal review, without an automatic user stop. Only when no
  references were supplied may the user explicitly agree a baseline. Rendering is not user approval when approval is
  required. If approved UI changes materially, raise or preserve the tier, recapture, and obtain approval again.
  Every UI tier conforms to `docs/design-language.md` (its checklist, states, and accessibility floor) or updates it in
  the same PR, with the reason.

## Ready means

The applicable steps are done, the floor holds, every validated finding is fixed or written into the PR as a known
limitation, and nothing in the diff surprises you on a final read. If step 3 or 5 turned up more than a couple of
problems caused by this change, run steps 1–6 once more after fixing them. Problems cluster. Missing UI evidence or
user approval required by the recorded tier is a blocker, never a known limitation.
