# mutation-analysis-caller-evidence — Classify mutation callers from semantic reference evidence

**row:** `mutation-analysis-caller-evidence` · **pri:** `Low` · **size:** `S` · **verified:** `c8dff1d7375b90ac734b54e60cd4d3aefc49c8ec`

## Anchors

- `src/RoslynMcp.Roslyn/Services/MutationAnalysisService.cs`
- `tests/RoslynMcp.Tests/MutationAnalysisSideEffectsTests.cs`

## Acceptance

- [ ] A direct invocation of a mutating implementation through its interface is reported when Roslyn binds the reference to that implementation. Preserve the caller phase and reject unrelated targets.
- [ ] For a settable property candidate, qualify actual writes and exclude read-only references such as `return target.Value`.
- [ ] Source-position and metadata-name locators report the same genuine project caller for the same resolved type; verify comparison across both supported protocol eras.

## Evidence

- L2, pre-existing, P2, I5. At `44c41b5e`, MutationAnalysisService.cs:405–416 and :451–476 filter callers using static receiver type and source spans. Interface references can be dropped, and property reads can pass the same caller predicate as writes.
- L2, pre-existing, P2, I5. Exact-base wire captures for the mutation lane reported one production caller via source position and none via metadata name for the same `SharedExpressionBindings` type, in both supported protocol eras. The body classifier's owner-compilation repair does not establish reference identity.
