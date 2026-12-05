# relocation-qualified-alias-references-unrewritten — Relocation never rewrites qualified or alias-target references to the moved type

**row:** `relocation-qualified-alias-references-unrewritten` · **pri:** `Medium` · **size:** `M`

## Anchors

- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs`
- `tests/RoslynMcp.Tests/NamespaceRelocationTests.cs`

## Acceptance

- [ ] After relocation, `Old.Selected` expressions and `using W = Old.Selected;` aliases bind to the new namespace and the solution compiles.
- [ ] Red-first tests for a qualified type reference and an alias target.

## Evidence

- reloc-b report sketch 3 (2026-11-18): the import pass only adds/removes plain usings; syntactically qualified references and alias targets are left pointing at the old namespace.

## Notes

Cold V2 review at bc58eb369fc4c20ecaf97c28ac82e52017afa85a found a remaining required alias form. Imports.cs declares extern alias Dep and global using Dep::Old. Consumer.cs uses bare Selected with no local extern alias. Both the control and cross-file projects compile. Legacy stable stdio infrastructure with the experimental change_type_namespace_preview route returned a binding refusal and no token for the valid cross-file fixture; repeating the extern alias in the consumer gives a valid token. The planned relocation cluster stays together. Reopen after a complete plan proves file-scoped extern resolution for consumers of global imports, preserves the established directive/comment and unchanged binding proofs, and runs both protocol eras. Source and receipt remain local.
