# relocation-consumer-type-reference-forms — Relocation consumer pass misses using static, fully-qualified, alias and cref references to the moved type

**row:** `relocation-consumer-type-reference-forms` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs`
- `tests/RoslynMcp.Tests/NamespaceRelocationTests.cs`

## Acceptance

- [ ] `using static Old.T;` (valid for a class or enum) is retargeted to `New.T`, red-first test (stale import compiles with errors today).
- [ ] Fully-qualified `Old.T` references are rewritten to `New.T`, red-first test.
- [ ] Type aliases `using S = Old.T;` are retargeted, red-first test.
- [ ] A cref to the moved type is retargeted (doc mode on) or the limit is the documented, tested outcome.
- [ ] change_type_namespace_preview is experimental, so no stable-surface rule applies.

## Evidence

- Probes (a)-(d) of the relocation-support-enum-delegate-types slice 1 plan, run on the base commit with a class: all stale (IsUnboundTypeNameSite excludes the memberAccess name).

## Notes

Cold V2 review at bc58eb369fc4c20ecaf97c28ac82e52017afa85a found a remaining required alias form. Imports.cs declares extern alias Dep and global using Dep::Old. Consumer.cs uses bare Selected with no local extern alias. Both the control and cross-file projects compile. Legacy stable stdio infrastructure with the experimental change_type_namespace_preview route returned a binding refusal and no token for the valid cross-file fixture; repeating the extern alias in the consumer gives a valid token. The planned relocation cluster stays together. Reopen after a complete plan proves file-scoped extern resolution for consumers of global imports, preserves the established directive/comment and unchanged binding proofs, and runs both protocol eras. Source and receipt remain local.
