# parameter-object-preview-refusal-reason — Deliver the parameter_object_preview refusal reason

**row:** `parameter-object-preview-refusal-reason` · **pri:** `Medium` · **size:** `M` · **deps:** `parameter-object-cross-project-invocation-identity`

## Anchors

- `src/RoslynMcp.Roslyn/Services/ParameterObjectRefusals.cs`
- `src/RoslynMcp.Roslyn/Services/ParameterObjectService.Feasibility.cs`
- `src/RoslynMcp.Host.Stdio/Tools/ParameterObjectTools.cs`

## Acceptance

- [ ] Recheck the `SliceLines` request after the cross-project invocation identity issue is resolved. Preserve valid caller previews and characterize the distinct missing-target result with an ordinary unresolved method name.
- [ ] A correct refusal reaches the caller with its authored reason (the description promises "Refuses with a reason"); an incorrect one is fixed.
- [ ] Check release impact of publishing refusal text against docs/release-policy.md before changing the wire message.

## Evidence

- P6-F12: 2/2 targets returned "The operation is not valid in the current state."
- Finding id and full call evidence: audit-reports/20261120T171538Z_roslynmcp_mcp-server-surface-test.md (local, git-ignored).

## Notes

Exact `314c2b35` raw screening returned the generic refusal for both historical requests in both protocol eras. Direct service evidence established two independent reasons. The actual `SliceLines` cross-project invocation is incorrectly rejected at `ParameterObjectService.cs:815–821`; the shared stable `suggest_refactorings` feasibility path makes the release impact of that fix uncertain. The second historical method cannot be found in the available tracked base and historical revisions; it resolves to null on the actual host. Establish valid current witnesses for correct refusals, including method groups, argument evaluation order, and omitted default arguments. Keep internal details private, preserve no-token behavior and the exact stable suggestion controls, and recheck stale retry metadata before selection.
