# test-heavy-integration-class-cost — Cut the per-test cost of InterfaceBaseTypeInsertionIntegrationTests

**row:** `test-heavy-integration-class-cost` · **pri:** `Medium` · **size:** `L` · **verified:** `847d7f94a4f3565da05208010a1397da04f1047f`

## Anchors

- `tests/RoslynMcp.Tests/InterfaceBaseTypeInsertionIntegrationTests.cs`

## Acceptance

- [ ] TRX shows what each case across the four interface base type insertion classes spends its seconds on (workspace load, restore, build, process start).
- [ ] The dominant cost is removed by shared fixture amortization or a cheaper fixture, without weakening any assertion.
- [ ] Mean cumulative hosted case seconds per run across the four classes drop measurably on `windows-latest` (baseline 1013s), measured from fresh hosted TRX.

## Evidence

- `CI_POLICY.md` 2026-10-29 recheck: mean TRX case seconds per run on `windows-latest` for `InterfaceBaseTypeInsertionIntegrationTests` is 1013s; MSTest runs a class's cases serially, so the class floors its leg's wall time.

## Context

- regression_shape: the class's mean hosted case seconds above a stated ceiling is visible in the collector report.
- Siblings: `test-heavy-integration-class-cost` (InterfaceBaseTypeInsertionIntegrationTests, 1013s), `test-heavy-class-cost-fork-native-admission`, `test-heavy-class-cost-moved-declaration-ownership`, `test-heavy-class-cost-crossproject-receiving-namespace`; `ci-shard-duration-profile-hosted` consumes the result.

## Notes

PR #2097 split the matrix by route. Compare matched case identities across all four classes.

### 2026-11-28 fixture coverage preflight

- At 14fd7775f86bf2cd7db677d795e7b3fb6dc4ee24, the standalone and cross-project routes each have 23 workspace cases. Dependency inversion and extract-and-wire each have 21. All 88 share the same fixture. The 10 standalone writer rows compile in memory and do not use that fixture.
- InterfaceBaseTypeInsertionIntegrationTests.cs checks compilation before preview, after reparse of the pending change, and after persisted reload (lines 162, 186, 203). TestInfrastructure/InterfaceExtractionTestContext.cs:76–82 compiles every project in each input solution.
- SampleApp and SampleLib.Tests both reference SampleLib. Removing either from the fixture would remove its compilation assertion at all three stages. The proposed fixture shrink was handed back before timed profiling. Preserve the project graph in a future cost change.
- Disposition: Agent-Collab table 01M8HD3Q5X22W0J3QWD9H500JT, handoff 53, coverage evidence 366 and agreement 367/369.
