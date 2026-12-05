# parameter-object-cross-project-invocation-identity — Resolve parameter-object invocations across compilations

**row:** `parameter-object-cross-project-invocation-identity` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ParameterObjectService.cs:806–821`
- `src/RoslynMcp.Roslyn/Services/ParameterObjectService.Feasibility.cs:89–100`
- `src/RoslynMcp.Roslyn/Services/RefactoringSuggestionService.cs:99–113`
- `tests/RoslynMcp.Tests/ParameterObjectPreviewTests.cs`

## Acceptance

- [ ] Reproduce the genuine direct invocation across the target and caller compilations and preserve distinct assembly and overload identities. Compare normal declaration and metadata locators. Confirm both callers of the shared binding path, including the existing simple project-reference control.
- [ ] Qualify the complete correction against the stable `suggest_refactorings` output before selection. Capture both negotiated protocol eras on the exact baseline and candidate. Preserve the schema, unrelated advisories, error envelopes, cancellation behavior and real stale metadata. Defer if the complete correction requires a major.
- [ ] If compatible, demonstrate the rewrite compiles and preserves behavior across every relevant caller. Verify one DTO, correct overload selection, preview token verification and safe refusal controls.

## Evidence

- L2, pre-existing, P2 / I5. At exact `314c2b35d270be74de05d4b9a6ff349c2ddac7c7`, an ordinary experimental `parameter_object_preview` for `SourceTextSlicer.SliceLines` and its `startLine` and `endLine` parameters returns generic `InvalidOperation` in both eras. The resolved caller at `WorkspaceResourceTests.cs:83` is a genuine invocation, but `ParameterObjectService.cs:815–821` rejects the different compilation's normalized symbol. The read-only feasibility path shares the condition and can suppress the parameter-object tool recommendation and change the advisory guidance. Its real wire impact is not yet qualified.
