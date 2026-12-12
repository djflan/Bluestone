# Bluestone context

- Read [the contribution rules](../../../../CONTRIBUTING.md) and the owning architecture and ADRs. Use the
  linked GitHub issue for the agreed scope and acceptance criteria; current ADR decisions take precedence over
  superseded descriptions.
- [PR readiness](../../pr-readiness/SKILL.md) owns the applicable gates and evidence, including lifecycle,
  concurrency, NativeAOT, and allocation checks. A build or simulated stream does not certify device timing;
  use the [hardware test plan](../../../../docs/hardware-test-plan.md) for native probes and label the setup.
- Apply the [platform support tiers](../../../../docs/platform-support.md). Review Windows/macOS behavioral
  regressions and shared invariants; do not make unsupported Linux timing or hardware claims.
- For visible UI, check the [design language](../../../../docs/design-language.md) and the proportional evidence
  required by PR readiness. Do not infer a rendered result from XAML or a view-model test.
- Use Microsoft Testing Platform filters, for example
  `dotnet test --project src/dotnet/Bluestone.Tests.Integration -- --filter-class "*PluginLeaseTests"`.
  Check that the selected tests actually ran.
