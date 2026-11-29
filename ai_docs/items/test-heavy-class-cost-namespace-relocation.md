# test-heavy-class-cost-namespace-relocation — test-heavy-class-cost-namespace-relocation

**row:** `test-heavy-class-cost-namespace-relocation` · **pri:** `Medium` · **size:** `S`

## Anchors

- tests/RoslynMcp.Tests/NamespaceRelocationTests.cs

## Acceptance

- [ ] Profile the 97 cases that retained the full fixture and attribute the dominant cost to workspace setup, project evaluation, compilation checks, or another measured mechanism.
- [ ] Preserve all case identities and assertions, including cross-project and bystander compilation checks.
- [ ] Compare the unmodified class and the candidate under the same Release settings and host load. Demonstrate a reproducible class wall-time reduction.
- [ ] Split the class only if measurements identify residual serial wall time and each split has proven private fixtures.

## Evidence

- Reach L0, pre-existing test cost, P3, I6. Follow-up explicitly requested if the fixture experiment does not ship.
- Windows pin 377295dc9cd1ef7d2bb98a2ed43e51a951a045e7. Exclusive same-host Release pair with normal fixture preparation, CI runsettings, and the class filter. Both TRXs contain the same 124 case names, all passed.
- Class wall time was 269.73s before and 268.37s after (0.5%).
- The candidate reused the SampleLib-only helper at 15 fixture sites (27 cases, 67.11s to 64.83s cumulative). The 97 cases on the existing fixture took 200.41s to 201.30s cumulative. One pair does not establish a material wall-time gain.
