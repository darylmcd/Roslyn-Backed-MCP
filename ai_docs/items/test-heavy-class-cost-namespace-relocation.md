# test-heavy-class-cost-namespace-relocation — Cut the per-test cost of NamespaceRelocationTests

**row:** `test-heavy-class-cost-namespace-relocation` · **pri:** `Low` · **size:** `S`

## Anchors

- `tests/RoslynMcp.Tests/NamespaceRelocationTests.cs`

## Acceptance

- [ ] Profile the 97 cases that retained the full fixture and attribute the dominant cost to workspace setup, project evaluation, compilation checks, or another measured mechanism.
- [ ] Preserve all case identities and assertions, including cross-project and bystander compilation checks.
- [ ] Compare the unmodified class and the candidate under the same Release settings and host load. Demonstrate a reproducible class wall-time reduction.
- [ ] Split the class only if measurements identify residual serial wall time and each split has proven private fixtures.

## Evidence

- Pre-existing L0/P3 test cost. The operator requested a backlog follow-up if the fixture experiment did not ship (Agent-Collab table 01M8HD3Q5X22W0J3QWD9H500JT, seqs 49, 52, and 69). The proposal to defer the fixture change and profile the retained cases (seq 350) was accepted in seqs 351 and 353. File under V4 as explicitly deferred work. Priority Low reflects the current evidence.
- Windows pin 377295dc9cd1ef7d2bb98a2ed43e51a951a045e7. Exclusive same-host Release pair with normal fixture preparation, CI runsettings, and the class filter. Both TRXs contain the same 124 case names, all passed.
- Class wall time was 269.73s before and 268.37s after (0.5%).
- The candidate reused the SampleLib-only helper at 15 fixture sites (27 cases, 67.11s to 64.83s cumulative). The 97 cases on the existing fixture took 200.41s to 201.30s cumulative. One pair does not establish a material wall-time gain.
