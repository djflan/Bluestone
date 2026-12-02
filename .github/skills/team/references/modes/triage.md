# Mode: triage

Turn a bug report, issue, or vague request into a scoped plan that `/team build` can run. No changes to the working
tree. When a reproduction test is the cheapest way to confirm the bug, write it in a temporary worktree
(`git worktree add <tmp dir> origin/main`). Report the test's code and result in the plan, then remove the worktree
with `git worktree remove --force <tmp dir>`.

## 1. Read the report (Lucas)

1. Fetch the issue if one is given (`gh issue view <n> --comments`).
2. Pull out: the expected behavior, the actual behavior, the platform, the devices or plugins involved, the version,
   and the steps. Identify the support tier and distinguish a regression in an existing capability from an
   unimplemented or unverified capability, using [`docs/platform-support.md`](../../../../../docs/platform-support.md).
3. Name what's missing. If the report can't be acted on without it, list the exact questions to ask the reporter and
   still produce the best plan the evidence allows.

## 2. Locate and reproduce (owner specialist)

Dispatch one owner (`references/roster.md`; Mike if no specialist fits) with a bounded search budget:
- find the owning code, its caller, and its test;
- state one hypothesis that a single cheap check could disprove, and run that check (a focused test, a log, a probe, or
  a code read);
- after two checks that don't confirm anything, stop and report the evidence.

Hardware-only bugs: say what would reproduce it on hardware (`docs/hardware-test-plan.md`) and what can be simulated.

## 3. Plan (Lucas)

```text
Summary: <one line>
Severity: critical | high | medium | low — <why>
Root cause: <confirmed | likely | unknown> — <evidence with path:line>
Outcome: <observable fix>
Acceptance checks: <2–5, including the test that fails today>
Scope: <files and areas> · Out of scope: <list>
Risks: <lifecycle, timing, platform tier and capability classification, compatibility>
Options: <2–3 options per governance.md: includes, skips and risk, team, elapsed delivery estimate, aggregate effort,
and user/CI waits>
Recommended: <option and why>
Next: /team build <a ready-to-run request naming the recommended option>
```

When an issue exists, offer to post the plan as a comment; don't post without being asked.
