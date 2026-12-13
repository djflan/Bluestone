# What not to report

- Build or type errors disproved by a build of the actual snapshot and target.
- Unrelated baseline behavior, unless the change newly exposes it or the user asked for a broader audit.
- Fixed or duplicate findings; verify the current head and the rest of the affected path first.
- Hypothetical inputs or interleavings excluded by a real invariant. Verify the invariant at its owning boundary.
- Missing compatibility the project explicitly does not promise, or a supported limitation misreported as a regression.
- A conflict with stale documentation when the current decision deliberately changed the behavior. Report a docs fix
  only if maintainers or users would still rely on the stale description.
- Formatting, naming, and stylistic preferences that do not affect behavior or follow an enforced rule.
