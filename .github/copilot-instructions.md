# Copilot instructions for Bluestone

For an explicit code or PR review, use Bluestone's [dual-model `code-review` skill](skills/code-review/SKILL.md).
It uses independent Claude and GPT reviewers on the same pinned snapshot and validates every finding. If a
client loads a single-pass skill with the same name, follow the repository copy instead and disclose any
unavailable model family.

Before opening or updating a non-trivial pull request (new behavior, a changed default, concurrency, lifecycle, IPC,
timing claims, or more than a few files), run the `pr-readiness` skill (`.github/skills/pr-readiness/SKILL.md`) and
fix regressions introduced by the change, missed acceptance checks, and violations of the engineering floor. Don't request extra review rounds to make up for skipping it.

Build, test, and contribution rules are in [CONTRIBUTING.md](../CONTRIBUTING.md). Work under an epic with an integration
branch (for example `epic/208-single-engine-graph`) follows CONTRIBUTING's epic rule and its tracking issue's execution
rules. Review findings are triaged as in `.github/skills/team/references/governance.md` ("Review triage and rounds"). Visible UI follows the design language,
"Signal & Surface", in [docs/design-language.md](../docs/design-language.md): tokens by key, never raw values.
Platform support tiers and their engineering obligations are defined in [docs/platform-support.md](../docs/platform-support.md).

Track work in GitHub issues. Before starting non-Direct work (a feature, a bug, an investigation), search for an
existing issue (`gh issue list --state all --search "<terms>"`) and amend it, or create one with the right labels and
milestone. Record research findings, user-confirmed decisions, and progress there as comments or body updates, and
keep its state current: link the PR with `Fixes #<n>` when the merge completes the issue, or `Refs #<n>` when work
remains that has no follow-up issue of its own, and close or reopen it when the work's status changes. Issues hold the history (research, decisions and their reasons, test results, progress); the
repository docs hold only live reference (how the system works now, ADRs, guides). Sabrina's charter
(`.github/agents/sabrina.agent.md`) defines the split.

`/team` runs delivery modes (build, council, review, triage) led by Lucas, the product and delivery lead. Lucas handles
eligible Direct work himself; otherwise he offers options with time estimates and staffs specialists only as needed:
usage is in
`docs/agent-team.md`, the workflow in `.github/skills/team/SKILL.md`, and member charters in `.github/agents/`.
