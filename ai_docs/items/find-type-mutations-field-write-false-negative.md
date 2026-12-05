# find-type-mutations-field-write-false-negative — Detect compound-assignment field writes in find_type_mutations

**row:** `find-type-mutations-field-write-false-negative` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/MutationAnalysisService.cs`
- `src/RoslynMcp.Roslyn/Helpers/SharedExpressionBindings.cs`

## Acceptance

- [ ] `find_type_mutations` on `RoslynMcp.Roslyn.Helpers.SharedExpressionBindings` reports `GetDeclarationSlot` (`_syntaxSlots ??= ...`) and does not report `Matches` for a write to a local Stack.

## Evidence

- G2-F3: 2/2 locator forms.
- Finding id and full call evidence: audit-reports/20261120T171538Z_roslynmcp_mcp-server-surface-test.md (local, git-ignored).

## Notes

5.x lane parked after the single V2 fix round, local head 29f123941ccf8c949a35b54005ea6261cf4cb41b. Red-first 9 expected review failures became 23/23 scoped green and both raw eras/locators retained their envelope. Fresh source re-review found two introduced regressions: MutationAnalysisService.cs:851,934–935 excludes a legitimate inherited framework collection mutator (sealed C : List<int>, Record calls this.Add(1)); :848,930–973 misses nested owned inline-array paths (InlineBuffer[] _buffers; Record assigns _buffers[0][0]). Base syntax reports CollectionWrite for both. Re-plan semantic receiver binding and add direct failing witnesses for both before reopening. Preserve pure Add negatives, genuine field writes and both stable wire eras. The local branch was neither pushed nor merged.
