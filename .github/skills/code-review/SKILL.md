---
name: code-review
description: Review a Bluestone branch or pull request using independent Claude and GPT reviewers on one pinned snapshot. Validate every finding against the code, tests, and linked GitHub acceptance criteria before reporting.
---

# Code review

Use this skill for a code or PR review. The goal is to catch lifecycle and cross-layer regressions in one pass, not
to count how many findings two reviewers return. The lead reviewer owns verification and the final verdict.
Under `/team`, [review mode](../team/references/modes/review.md) runs this procedure and adds specialist reviewers for
the touched paths; Lucas is the lead.

## 1. Pin the snapshot

- For a PR, record its URL, base and head SHAs, merge base, and observation time. For a branch or local change,
  capture the requested comparison, including uncommitted changes if in scope. Never assume the current checkout
  matches the requested head.
- Give both reviewers the identical read-only snapshot. For a committed head, use an isolated checkout at that SHA
  if available. For uncommitted work, capture the complete diff and changed files in an isolated snapshot without
  modifying the user's checkout or index. Do not switch, stash, or clean the user's working tree. Remove only
  temporary resources created for the review.
- Gather the linked GitHub issues, acceptance criteria, recorded decisions, full diff, and changed-file list.
  Retrieve prior threads and replies separately: the lead uses them for triage, but does not prime the independent
  reviewers with them. Use [GitHub review mechanics](references/github-review-mechanics.md).
- Read the applicable repository instructions and [Bluestone context](references/repo.md). Record the expected
  behavior and the paths the issue explicitly requires. A missing path is a lead to investigate, not proof by itself.
- For a story in a multi-phase plan (for example, an epic with an integration branch), give both reviewers a **context
  packet** as part of the intent:
  - the plan's execution rules;
  - the story's scope, exclusions and later stories;
  - the lifetime of the touched code (permanent, adaptable, or transitional: removed by a named later step);
  - the governing ADR sections.

  The packet describes the plan, not the implementer's reasoning.

## 2. Run two independent reviews

Use one Claude reviewer and one GPT reviewer by default. Choose capable models from the host's available families,
respect user choices and host model controls, and record the actual models and effort. For expensive reviews on
concurrency, real-time paths, IPC, or saved-work changes, recommend higher effort; get approval before increasing
the requested review budget.

Fill in the [canonical reviewer prompt](references/reviewer-prompt.md) once and give both reviewers the same text.
Use read-only general-purpose subagents, not the built-in `code-review` agent, whose output contract is different.
Run them concurrently when supported. Do not pass your suspicions, earlier bot findings, or one reviewer's output
to the other.

If the host cannot dispatch a family natively, use an authorized read-only CLI if available. For example, inspect
`copilot --help` first and confirm the host supports these restrictions:

```text
copilot -C <isolated-checkout> --model <model> --reasoning-effort <effort> \
  --add-dir <context-dir> --add-dir <skill-dir> \
  --available-tools view,glob,grep --allow-tool=read \
  --disable-builtin-mcps --no-ask-user -s -p "<canonical prompt>"
```

Do not bypass content or tool restrictions. Keep the diff, context, and raw reviewer output private; report only
what is needed to explain findings. Run each reviewer once. If a family is unavailable or a run fails, state which
one and why. Report the resulting coverage as partial, never as a completed dual review. Do not silently substitute
another model of the same family for the missing family or retry automatically.

## 3. Establish ground truth

Use the [defect catalog](references/defect-catalog.md) for likely failures and the [noise list](references/noise.md)
to rule out false positives. While the reviewers work, the lead should:

- Trace new fields, events, or ownership rules through their callers, consumers, and alternate hosts.
- Check history for removed behavior that was intentional, and read late defensive changes rather than relying on
  the initial commit.
- Run the narrowest relevant tests at the pinned head, in isolation. If the change is real-time sensitive, keep
  timing measurements separate from concurrent builds and tests. Distinguish inspection, test execution, runtime
  evidence, and native timing evidence. Do not assume a green CI job ran the relevant test.

## 4. Validate and report

1. Merge duplicates by failure mechanism and affected behavior. Check for the same mechanism in sibling paths.
2. Verify **every** proposed finding under the actual callers and runtime conditions. Two reviewers agreeing is
   not proof. Test or reproduce when necessary; keep an unresolved concern separate and name its cheapest check.
3. Attribute each finding: introduced, pre-existing but newly exposed, or pre-existing and unrelated. Drop unrelated
   findings unless the user asked for them. Treat unresolved acceptance ambiguities as questions, not defects.
4. Reconcile existing review threads against the current code. Mark findings new, still open, partially fixed,
   accepted by decision, or cleared. Resolution status alone does not establish correctness.
5. Refresh the PR head before reporting. If it moved, disclose the mismatch and check the delta before calling a
   finding current.

Report the pinned SHAs, available reviewer models and run statuses, and a verdict: **not ready**, **implementation
complete but verification incomplete**, **ready for review**, or **merge-ready**. List findings most severe first,
with location, concrete failure sequence, evidence level, origin, and a fix or defer recommendation. Include which
acceptance criteria are satisfied, failed, or unproven, which prior comments were cleared, and what was not verified.

Severity: **P0** data loss, security, or outage; **P1** user-visible regression or broken acceptance criterion;
**P2** reachable edge-case defect; **P3** quality issue. Do not pad the report with P3s. Severity describes the defect.
What to do about it is decided by the triage classes in
[team governance](../team/references/governance.md#review-triage-and-rounds) (Blocking, Required, Deferred, Out of
scope), using the code's lifetime when a context packet supplies it.

The review is read-only. Report in the conversation unless the user authorizes posting. Neither fix production code
nor post, dismiss, or resolve GitHub threads as part of an assessment alone.
