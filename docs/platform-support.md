# Platform support

This document is the authoritative policy for the platforms Bluestone develops, validates, and supports. The
support tiers describe our commitments, not which environments the software is allowed to run on. Bluestone may
work outside the listed reference configurations; we do not impose artificial runtime restrictions on those
environments.

The README links here for the concise user-facing support summary. Release-specific feature evidence belongs in
the [Release 1.0 matrix](https://github.com/djflan/Bluestone/issues/169); technical implementation decisions and measurements remain in their
own [ADRs](adr/) and [hardware test plan](hardware-test-plan.md).

## Support tiers

| Commitment | Tier 1 — Primary | Tier 2 — Experimental reference | Tier 3 — Community-supported |
|---|---|---|---|
| Environments | Windows and macOS | Ubuntu 24.04 LTS, x86-64 and AArch64, using the reference environment below | Other distributions, desktop/display configurations, unqualified OS versions, architectures, and environments |
| Support | Official, active | Experimental, best effort | No formal support commitment |
| Maintenance | Actively maintained and prioritized | Maintained as product value and available resources permit | Community-driven |
| Validation | Comprehensive platform testing; native hardware where appropriate | Reasonable compatibility and regression checks; hardware required for Linux timing/performance claims | No routine validation promised |
| Feature parity | Expected where technically reasonable | Not required | Not required |
| Platform-specific release blockers | Severity-dependent | Not ordinarily | No |
| Reports and contributions | Welcome | Welcome | Welcome |
| Defect resolution | Prioritized | Discretionary | No commitment |

### Tier 1 — Windows and macOS

These are Bluestone's primary development and release platforms. They receive the full intended product experience,
feature parity wherever technically reasonable, comprehensive validation, and active defect prioritization.
Platform-specific regressions may block feature completion or a release according to severity. Where operating
systems differ, provide an equivalent user experience when practical; identical implementation is not required.

### Tier 2 — Ubuntu 24.04 LTS

Linux is experimental, best effort, and not required to reach simultaneous feature parity with Tier 1. Preserve
existing capabilities where reasonably possible, keep buildability an ordinary engineering objective, and perform
proportionate compatibility and regression checks. State clearly what has and has not been verified. A Linux-only
capability gap or regression does not ordinarily block Tier 1 feature delivery or release.

Accept Linux reports and prioritize fixes by severity, product value, and available resources. Require native
hardware evidence before making Linux real-time audio, MIDI timing, performance, or reliability claims. Virtual
machines and successful builds are useful for preliminary development and functional checks, but they are not
substitutes for native hardware evidence.

#### Reference environment

The reference configuration is **Ubuntu 24.04 LTS with GNOME in its default Wayland session and XWayland enabled**,
on both x86-64 and AArch64. This follows the distribution's normal desktop
direction while exercising Bluestone's current X11 plugin-editor path through XWayland. It does not imply native
Wayland plugin-editor support. We do not commit to qualifying multiple desktop environments or both native X11 and
Wayland sessions as parallel reference targets.

The current audio and MIDI integration is ALSA-based. Native validation should identify the ALSA PCM device and
sequencer setup used. Ubuntu's default PipeWire routing through ALSA compatibility is not yet a qualified Bluestone
configuration; do not claim it works reliably or meets timing targets without testing it on the target hardware.
Record the Ubuntu point release, kernel, display session, CPU architecture, audio route, MIDI endpoint, and device
when reporting platform results.

Build prerequisites include the .NET 11 SDK, Rust 1.88 or later, `pkg-config`, and ALSA development files; runtime
use depends on the available ALSA libraries and devices. See [Contributing](../CONTRIBUTING.md) and the
[native technology policy](adr/0026-native-technology-policy.md) for toolchain and CPU requirements.

The same reference distribution and desktop environment apply to both CPU architectures, but their evidence is not
interchangeable. ARM64 virtualization is acceptable for development and preliminary functional validation. It does
not validate native ALSA ABI behavior, hardware integration, real-time timing, or performance on AArch64.

| Architecture | Current evidence and feasibility |
|---|---|
| x86-64 | The project has Linux x64 build and functional CI coverage. This is useful software validation, not native audio/MIDI hardware or timing evidence. The .NET 11 minimum is x86-64-v2, so the target does not include every x86-64 processor. |
| AArch64 | The native toolchain and source contain Linux ARM64 paths, and release packaging has an ARM64 target. There is no regular ARM64 functional CI suite or native hardware evidence. Buildability is a reasonable objective, but the ALSA ABI and device behavior still need verification on native hardware. |

#### Architecture and validation status

Linux x86-64 and AArch64 are experimental reference architectures, not interchangeable validation targets. Keep
buildability for both where the current toolchains, dependencies, and abstractions reasonably allow it. A Linux
artifact or architecture-specific source path is not proof of a successful build, functional application, native
integration, or hardware behavior on that architecture.

The existing Linux implementation uses ALSA and X11 for its platform-specific paths. Native Wayland plugin editors
and reliable computer-keyboard MIDI forwarding while an X11/XWayland plugin editor is active are not currently
supported. Linux MIDI input and system reduced-motion preference detection also have documented gaps. Consult
[plugin hosting](plugin-hosting.md), the [engineering handoff](engineering-handoff.md), and the linked issues for
the current behavior; this policy does not remove existing functionality.

Keep these evidence levels distinct in issues, reviews, and release notes:

1. **Compilation:** source compiled for the stated target.
2. **Startup:** the application launched on the stated target.
3. **Functional validation:** the named workflows passed in that environment.
4. **Native integration:** the actual display, audio, MIDI, or device integration was exercised.
5. **Timing and real-time reliability:** timing-sensitive behavior was measured with the named setup.
6. **Performance and reliability:** representative native hardware and workloads were measured.

CI, containers, and VMs may establish the first levels they actually exercise. They do not establish later levels
without corresponding tests and hardware. See the [hardware test plan](hardware-test-plan.md) and
[timing measurement policy](adr/0043-timing-targets-and-measurement.md).

### Tier 3 — Community-supported environments

Tier 3 includes environments outside the qualified Tier 1 and Tier 2 configurations, including other Linux
distributions, desktop environments, display setups, OS versions, and processor architectures. Bluestone may build
and run there, and technically sound contributions are welcome. Compatibility, stability, performance, and feature
availability are not guaranteed; routine validation and investigation are not required. Environment-specific
issues are not release blockers. Compatibility work is considered on technical merit, user value, and ongoing
maintenance cost, and must not dictate shared architecture or release schedules.

## Feature completion and issue classification

A feature is complete when its intended behavior is implemented and validated on applicable Tier 1 platforms, its
architecture preserves reasonable cross-platform options, relevant Tier 2 behavior is understood as far as
proportionate, and limitations or deferred platform work are recorded. Unsupported functionality must fail
gracefully without threatening application stability or user data. Tier 3 validation is not a standard completion
requirement.

## Validation and release gates

Shared quality gates and applicable Tier 1 checks remain mandatory. Tier 2 Linux builds and diagnostic results must
remain visible and actionable, but a Linux-only failure does not ordinarily block an unrelated Tier 1 feature or
release. Preserve practical Linux x86-64 and AArch64 build checks without creating a broad distribution or desktop
matrix. Tier 3 checks are optional.

Evaluate release readiness independently by platform where the release workflow permits it. A Linux artifact is
published only when its own build succeeds; an unavailable experimental artifact must be clearly identified and must
not by itself prevent successful Windows or macOS publication. A Tier 1 build failure, shared quality failure, tag
failure, or release-notes failure still blocks publication. Do not hide Tier 2 failures behind a success-shaped job
result. A CI build, startup test, or VM run must not be described as native integration, timing, or performance
validation.

Use these classifications to set acceptance criteria and decide whether a finding blocks:

- **Core product defect:** intended behavior fails independently of a platform-specific capability.
- **Shared architectural defect:** a common contract or boundary is wrong. Do not dismiss it because a lower-tier
  platform exposed it first.
- **Platform-specific defect or regression:** a previously available supported behavior is broken. Assess its
  severity under the affected tier.
- **Capability limitation:** a platform-specific implementation does not exist or is explicitly unavailable. This is
  not automatically a defect or a failure of shared architecture.
- **Unverified capability:** evidence is incomplete. Do not present it as verified.
- **Platform-specific enhancement:** a new capability whose value and ongoing cost should be evaluated before
  implementation.

Security, data integrity, destructive behavior, and other engineering-floor issues remain actionable on every tier.
Do not knowingly ship unsafe behavior because it occurs on Tier 2 or Tier 3; disable or withhold the affected
capability or distribution when necessary.

## Proportionality and investigation limits

Before pursuing a platform-specific workaround, identify the platform limitation, a straightforward safe alternative,
the user-facing cost of deferral, and the expected implementation and maintenance burden. Set an investigation budget
and stopping condition that fit the feature's value and complexity.

When that budget is reached, or the next approach requires disproportionate compatibility infrastructure, stop and
reassess rather than escalating workarounds indefinitely. Document the capability limit, preserve useful research
and architectural extension points, create or update an appropriate backlog item, and continue the primary feature
when safe. Do not silently expand scope through compatibility work.

The Director may defer Tier 2 capabilities within this policy and should account for opportunity cost. Substantial
platform infrastructure—such as private compositor work, global keyboard hooks, cross-process input brokers, broad
desktop-specific workarounds, or architecture translation—requires explicit project-owner approval before work
begins. Architectural extensibility is not a commitment to implement a capability immediately.

## Responsibilities

- **Director:** protect product momentum, set proportionate investigation budgets, defer lower-tier capabilities
  when justified, and escalate substantial infrastructure proposals.
- **Architects:** preserve platform boundaries and shared architecture without introducing speculative compatibility
  frameworks or allowing Tier 2 limitations to dictate Tier 1 design.
- **Implementation engineers:** deliver Tier 1 behavior, maintain reasonable Tier 2 buildability and compatibility,
  identify unsupported capabilities, and avoid disproportionate workarounds.
- **QA and reviewers:** evaluate criteria by tier; distinguish regressions, shared defects, capability limits, and
  unverified behavior; never claim an untested capability is verified.
- **UI and UX specialists:** uphold Tier 1 quality, provide graceful differences where platform capabilities vary,
  and do not compromise Tier 1 experience solely for the lowest common denominator.

## Current Linux follow-ups

These are known limitations and validation work, not Tier 1 release gates:

- [#153 — Linux plugin-editor focus restoration](https://github.com/djflan/Bluestone/issues/153): defer focus
  restoration improvements unless safe user intent and window-manager behavior can be established; do not steal
  focus on background closes.
- [#152 — computer-keyboard MIDI in Linux X11/XWayland editors](https://github.com/djflan/Bluestone/issues/152):
  retain the documented limitation; do not compromise desktop shortcuts or use unsafe global input capture.
- [#151 — native Wayland plugin-editor hosting](https://github.com/djflan/Bluestone/issues/151): treat as a separate
  long-term platform initiative with a feasibility proof before substantial infrastructure.
- [#117 — native Linux hardware validation](https://github.com/djflan/Bluestone/issues/117): retain as a maturity
  and evidence initiative for both x86-64 and AArch64; it does not block unrelated Tier 1 work.
- [#156 — Linux reduced-motion preference detection](https://github.com/djflan/Bluestone/issues/156): keep as a
  documented Tier 2 enhancement, not a Linux release gate.

Preserve the technical findings in those issues and the engineering handoff. Deferral is a prioritization decision,
not a judgment that the underlying problem is unimportant.

## Community contributions and reassessment

Contributors can help with Ubuntu reference builds, native x86-64 and AArch64 validation, ALSA devices and MIDI,
Wayland/XWayland plugin hosting, input safety, and accessibility integrations. Contributions must still meet
Bluestone's security, architectural, performance, and usability standards. Successful community use does not by
itself promote an environment to a higher tier.

Reassess the reference environment and support maturity periodically against upstream support lifetimes, verified
capabilities, available maintainers, and user value. Promotion to a higher tier requires a deliberate governance
decision and demonstrated validation capacity.

For users, the practical summary is:

> Bluestone provides experimental Linux support targeting Ubuntu 24.04 LTS on x86-64 and AArch64. Linux functionality
> is developed on a best-effort basis and may differ from Windows and macOS in feature availability, native
> integration, and validation coverage. Known limitations are documented as the platform evolves.
>
> Bluestone may also build and run on other platforms. These environments are not routinely tested or officially
> supported by the development team, and compatibility, stability, performance, and feature availability are not
> guaranteed. Users are welcome to explore them, report issues, and contribute compatibility improvements. Resolution
> of Tier 3 issues depends on community contributions and available development resources; such issues are not
> release-blocking.
