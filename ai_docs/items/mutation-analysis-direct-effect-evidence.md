# mutation-analysis-direct-effect-evidence — Require direct, in-place mutation evidence in method bodies

**row:** `mutation-analysis-direct-effect-evidence` · **pri:** `Low` · **size:** `S` · **verified:** `c8dff1d7375b90ac734b54e60cd4d3aefc49c8ec`

## Anchors

- `src/RoslynMcp.Roslyn/Services/MutationAnalysisService.cs`
- `tests/RoslynMcp.Tests/MutationAnalysisSideEffectsTests.cs`

## Acceptance

- [ ] Calling a name-matched immutable collection method such as `ImmutableList<T>.SetItem` without changing instance state does not attribute a collection write to the method. Preserve genuine mutable collection mutations.
- [ ] A method that creates or returns a delegate or local function with a field assignment is not classified as a direct writer merely because the nested body contains the assignment. Exercise a true direct write and preserve the supported caller and scope contracts.

## Evidence

- L2, pre-existing, P2, I5. At `44c41b5e`, MutationAnalysisService.cs:805–823 classifies by member names, including immutable APIs that return a fresh value.
- L2, pre-existing, P2, I5. The descendant traversals at `:786` and `:805` walk deferred bodies. Code such as `Action Make() => () => _state = 1;` can report `FieldWrite` for creation of the delegate without executing it.
