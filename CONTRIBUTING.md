# Contributing to Bluestone

Thanks for your interest in Bluestone. Contributions are welcome in recording, editing, sequencing, MIDI and hardware integration, audio, plugin hosting, devices, platform adapters, accessibility, visual design, documentation, and testing.

By participating you agree to follow the [Code of Conduct](CODE_OF_CONDUCT.md).

## Before you start

- **Bugs and small fixes:** open a pull request directly, or open an issue first if you are unsure.
- **New features or architectural changes:** open an issue to discuss the approach before writing much code. Consequential decisions are recorded as architecture decision records in [docs/adr/](docs/adr/).
- **Security problems:** do not open a public issue; see [SECURITY.md](SECURITY.md).

Read the [product vision](docs/product-vision.md), [product roadmap](docs/roadmap.md), relevant [1.0 slice issue](https://github.com/djflan/Bluestone/milestone/1) (milestone 1.0), [architecture overview](docs/architecture.md), and decision records first. The [engineering handoff](docs/engineering-handoff.md) contains regression constraints and implementation traps that product documents intentionally omit.

In particular:

- timing, recording placement, playback, and export claims need measurements rather than adjectives;
- hardware and software should enter the musician's workflow as peer devices even when their implementation differs;
- ordinary workflows use sensible defaults and must not require manual signal-graph construction;
- device profiles (what an instrument understands) stay independent of endpoints (where messages are sent); and
- user-facing work must preserve Bluestone's shared interaction patterns and visual design system, as written in the [design language guide](docs/design-language.md).

## Development setup

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download) (see `global.json` for the required feature band) and Rust 1.88 or later (Rust 2024 edition; `dotnet build` builds the crates in `src/native/` with `cargo`). On Linux, also install `libasound2-dev` (ALSA, for audio output) and `pkg-config`. See the [platform support policy](docs/platform-support.md) for the Linux reference environment and support limits: Ubuntu 24.04 LTS with GNOME Wayland and XWayland; Linux audio and MIDI integration is ALSA-based, and the default PipeWire route is not yet qualified. Builds, CI, and release archives do not by themselves establish native hardware, timing, or performance validation. Contributions and reports from other configurations are welcome; those environments are community-supported and are not routinely validated.

Standard Windows builds, CI, and releases use WASAPI only while ASIO licensing is pending. Do not enable the ASIO feature until the required Steinberg agreement is signed. For an ASIO development build after signing, install LLVM with `libclang`, obtain Steinberg ASIO SDK 2.3.4, set `CPAL_ASIO_DIR`, and explicitly pass `-p:BluestoneAsio=true`; always set the SDK path because `asio-sys` otherwise downloads its own copy. The SDK is not committed and uses Steinberg's proprietary licence, not GPLv3. Windows ARM64 builds use WASAPI only. Then from the repository root:

Set `BLUESTONE_SETTINGS_DIR` to a scratch directory to isolate an app run's settings, themes, plugin cache, custom plugins, and profiles. Unset it for normal use.

```sh
dotnet restore src/dotnet/Bluestone.slnx
dotnet build src/dotnet/Bluestone.slnx
dotnet test src/dotnet/Bluestone.slnx
dotnet format src/dotnet/Bluestone.slnx --verify-no-changes
```

If you change Rust code, also run `cargo fmt --check`, `cargo clippy --all-targets -- -D warnings`, and `cargo test` in `src/native/`. After changing a crate's dependencies, run `cargo build` there once and commit `src/native/Cargo.lock` (builds use `--locked`).

Packages are restored only from nuget.org: the repository's `nuget.config` clears inherited sources and maps every package to it, as central package management requires. Add a mapping there if a package ever needs another source.

Warnings are treated as errors and code style is enforced during the build; `.editorconfig` defines the style. Build conventions are described in [ADR 0002](docs/adr/0002-build-and-test-conventions.md).

Rust code lives in `src/native/crates/` and is used only where [ADR 0026](docs/adr/0026-native-technology-policy.md) allows it: when a measurement shows managed code cannot meet a real-time requirement, or when a native interface such as plugin binaries requires it. Everything else is C#. Rust dependencies must be MIT-compatible (MIT, Apache-2.0, BSD, ISC, Zlib); GPL crates such as `vst3-sys` are not used.

Tests load Bluestone's own test plugins (`src/native/crates/bluestone_test_plugins`, built as a VST 3 bundle and a CLAP module). Third-party plugins used for local testing are installed on your machine and never committed.

## Pull requests

1. Fork the repository and create a branch from `main`.
2. Keep each pull request focused on one change.
3. Include tests that do not require contributors to own specific hardware or software. Tests must skip cleanly, with a reason, when what they need is missing: a platform MIDI service, an audio output device (CI runners have none), or an installed third-party plugin.
4. State which hardware behavior was physically verified and which was simulated (for example with a software synth or the MIDI monitor). See [docs/hardware-test-plan.md](docs/hardware-test-plan.md).
5. Update documentation, and add or update an ADR when you change a consequential design decision.
6. For user-facing behavioral, material, or directional work, test the complete workflow and review the running UI at compact and normal sizes. For a localized appearance-only correction, inspect the affected element in the relevant state and size. In either case, follow the [design language guide](docs/design-language.md) and its checklist, use the shared tokens and controls, and state what was checked for keyboard use and accessibility when those behaviors could change. A headless frame proves rendering, not product coherence.
7. Use the risk-appropriate mandatory gates in [PR readiness](.github/skills/pr-readiness/SKILL.md). Behavioral .NET or broad code changes run the Release solution build, formatting verification, and unit, integration, and UI suites. A localized appearance-only change with no behavior, binding, build-graph, native, dependency, or generated-code impact needs a focused Release desktop build, a running-app visual check, a formatting check scoped to any changed C# files still present, and any applicable focused UI test. Documentation-only changes skip build and tests. Rust, engine, timing, hardware, and plugin-host changes add their specified gates. A failed mandatory gate blocks delivery. The only exception is a [pre-existing local test failure explicitly accepted by the maintainer](.github/skills/team/references/governance.md#pre-existing-local-test-failure). CI runs the broad gates on Linux, macOS, and Windows, except the Core MIDI tests, which are unreliable on hosted runners; if you change the Core MIDI adapter, run them locally on a Mac. The audio device tests and the tests with installed plugins and plugin editors (`AudioDeviceTests`, `InstalledPluginTests`, `PluginEditorTests`) skip in CI, which has no audio devices or plugins; if you change that code, run them locally.
8. CI does not start on its own. When a change needs it, a maintainer runs it on the branch once review is done, with `gh workflow run ci.yml --ref <branch>` (or **Run workflow** on the Actions tab). The run reports the `Build and test` checks on the branch's head commit. For a macOS-only diagnostic, use `gh workflow run ci.yml --ref <branch> -f macos_only=true`; this does not replace the full cross-platform gate. GitHub does not attach a dispatched run to the pull request, so the checks are not required to merge. The maintainer decides whether a change needs a run; appearance-only and documentation-only changes usually don't. When a run is needed, confirm it completed on the head commit, that Tier 1 and shared quality gates pass, and assess any Tier 2 result against the [platform support policy](docs/platform-support.md). A Tier 2-only Linux failure does not ordinarily block an unrelated Tier 1 merge or release; keep it visible and actionable. If a release omits a Linux artifact, disclose the omission clearly in its release summary or notes. Pushing again needs another run first. A fork's branch can't be run directly; a maintainer pushes the same commit to a branch in this repository and runs it there.
9. Every pull request to `main` needs an approving review from the code owner in [`.github/CODEOWNERS`](.github/CODEOWNERS), and every review thread must be resolved. The maintainer's own pull requests are merged with the administrator bypass (`gh pr merge <n> --merge --admin`), only after the maintainer explicitly asks for that merge.
10. A large architectural migration can use an epic integration branch, `epic/<issue>-<slug>`, protected like `main`. Its stories branch from it, target it, and link their issues with `Refs #n`. On merge, the issue gets the `merged-to-epic` label. The epic merges into `main` only at its planned milestones, through a pull request that lists `Fixes #n` for every included story. `main` is merged into the epic (never rebased) before each milestone and whenever the epic needs a change that landed on `main`. The epic's tracking issue holds its milestones, review rules and limitations ledger.
11. Write commit messages as a short imperative summary, for example `Add WinMM MIDI output adapter for Windows`.

### Agent team

Copilot users can run `/team [build|council|review|triage] <request>` to put a named team of specialist agents on a
change: a builder, QA, a skeptic reviewer, UI craft, UX and accessibility, architecture, real-time timing, native
platforms, a musician advocate, and docs. A director agent scopes the work, staffs the team, and picks each member's
model. How to use it is in [docs/agent-team.md](docs/agent-team.md); the workflow is in
[.github/skills/team/](.github/skills/team/SKILL.md), and each member's charter is in
[.github/agents/](.github/agents/). Its output is held to the same rules as any other contribution.

### Versions and releases

Every commit that lands on `main` is tagged with the next version (`vX.Y.Z`) by the [version workflow](.github/workflows/version.yml), and the app shows that version with its commit, for example `v0.4.0 a32f6d1`. The bump is patch unless the message of the commit that lands asks otherwise. Put a token in the **pull request title**: a merge commit includes it, and a squash merge uses it as the message. Tokens are case-insensitive.

| Token | Effect (from `v0.3.7`) |
|---|---|
| none | `v0.3.8` |
| `[minor]` | `v0.4.0` |
| `[major]` | `v1.0.0` |
| `[skip version]` | no new tag |
| `[release]` | bump as above, then build every platform and publish a GitHub Release |
| `[pre-release]` or `[prerelease]` | the same, marked as a pre-release |

`[skip version]` wins over `[major]`, which wins over `[minor]`, and a pre-release token wins over `[release]`. `[skip version]` with a release token builds and releases the latest tag again without a new version. To build and release an existing tag by hand (for example after a failed build), run the Version workflow from the Actions tab and give it the tag. Only the commit that lands on `main` is read, so a token in one of a pull request's own commits has no effect. Each run tags every untagged commit on `main` since the latest tag, oldest first, so a merge whose run was cancelled (GitHub keeps only the newest waiting run) is still tagged with its tokens; if several of them ask for a release, the last one is built.

A release builds a self-contained, unsigned archive for macOS (Apple silicon and Intel), Windows (x64 and ARM64), and Linux (x64 and ARM64). Linux archive targets do not imply native integration or compatibility validation; see the [platform support policy](docs/platform-support.md). A release does not run the tests again: the pull request checks already did. Builds made without tags (CI, or a clone without tags) show `v0.0.0`. To try the rules, run `.github/scripts/next-version.test.sh` and `.github/scripts/tag-commits.test.sh`.

#### Release notes

The version workflow generates notes from the most recently published release in the target tag's history, including prereleases but excluding drafts and releases on unrelated branches. Unpublished intermediate tags do not shorten the changelog. A first release includes the full history. The PR/version table, every non-merge commit, counts, and comparison link come directly from Git and the GitHub API.

Copilot CLI writes the narrative from PR **Release notes** sections (or **Summary** when empty), commit subjects, and the released version's current compatibility/limitation documentation. Prefer concise user-facing changes, upgrade caveats, and remaining limitations in the PR template's optional Release notes section; do not present planned work as implemented. The narrative must include an overview and highlights, use a checked JSON shape, and cite only supplied evidence. Verified source labels and URLs are normalized to their evidence IDs; unknown or ambiguous references are rejected. A rejected successful response gets one corrective request, bounded to 90 seconds, before the deterministic fallback. Commit citations are grouped under their owning PR to keep the prose readable. No source-code diffs are sent, and Copilot cannot execute commands, write files, or browse URLs.

Generation runs in a separate read-only job with `copilot-requests: write`, using the short-lived `GITHUB_TOKEN`; no personal-token secret is required. In a personal repository, requests use the owner's Copilot entitlement. Organization repositories must enable the Copilot CLI organization-billing policy. Set the repository Actions variable `RELEASE_NOTES_AI` to `false` to disable the narrative. Inference/installation failures, oversized input, or invalid narrative produce explicit workflow warnings and complete deterministic notes rather than blocking the release. Git/GitHub history failures still fail the job instead of publishing incomplete notes.

Re-releasing an existing tag replaces the archives and release kind but preserves its notes, including manual edits. Run the focused helper tests with:

```sh
python3 .github/scripts/release-notes.test.py
```

To inspect a new tag's notes without publishing, run `python3 .github/scripts/release-notes.py prepare vX.Y.Z --directory /tmp/bluestone-notes`, then `python3 .github/scripts/release-notes.py compose --directory /tmp/bluestone-notes`. This uses the complete deterministic fallback unless a Copilot response is supplied as `/tmp/bluestone-notes/summary.json`. Preparation of an already released tag deliberately leaves its notes unchanged; `prepare --regenerate` explicitly opts into producing replacement notes, which must then be published separately. The normal release workflow never passes that override.

## Device profiles

Profiles are data, not code. Follow the format and contribution rules in [docs/profiles.md](docs/profiles.md). In short: include provenance, state verification honestly, and only submit material you have the right to redistribute.

## Content you must not contribute

- Vendor logos, manual scans, firmware, ROM content, proprietary binaries, or copied vendor artwork or text.
- Third-party plugins, including free and open-source ones; install them locally for testing.
- MIDI files or other samples you do not have the right to redistribute.

Compatibility names must be used factually and must not imply vendor affiliation, certification, sponsorship, or endorsement. Describe other products as workflow or design references ("inspired by the workflow of …"), never as something Bluestone clones, ports, or is officially compatible with, and do not state who owns a name unless the owner's own published material says so. See [TRADEMARKS.md](TRADEMARKS.md).

## License

Bluestone is licensed under the [MIT License](LICENSE). By submitting a contribution you agree that it is licensed under the same terms.
