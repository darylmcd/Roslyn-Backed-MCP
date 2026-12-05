# relocation-consumer-attribute-suffix-reference-sites — Match attribute names without the Attribute suffix as moved-type reference sites

**row:** `relocation-consumer-attribute-suffix-reference-sites` · **pri:** `Medium` · **size:** `S`

## Anchors

- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs`
- `tests/RoslynMcp.Tests/NamespaceRelocationTests.cs`

## Acceptance

- [ ] A consumer that uses the moved attribute type as `[Selected]` (type `SelectedAttribute`) with `using Old;` keeps compiling after change_type_namespace: it gains `using New;` (red-first test; same-mechanism check for `typeof(...)`, `nameof(...)` and arity-differing names).

## Evidence

- Cold review of the reloc PR-B (consumer-scope identity) follow-up 1: IsUnboundTypeNameSite and the mentionsType pre-filter compare the identifier to the type name exactly, so the attribute suffix form is not a reference site. Pre-existing before that PR; arity is also ignored (minor).

## Notes

Cold V2 review at bc58eb369fc4c20ecaf97c28ac82e52017afa85a found a remaining required alias form. Imports.cs declares extern alias Dep and global using Dep::Old. Consumer.cs uses bare Selected with no local extern alias. Both the control and cross-file projects compile. Legacy stable stdio infrastructure with the experimental change_type_namespace_preview route returned a binding refusal and no token for the valid cross-file fixture; repeating the extern alias in the consumer gives a valid token. The planned relocation cluster stays together. Reopen after a complete plan proves file-scoped extern resolution for consumers of global imports, preserves the established directive/comment and unchanged binding proofs, and runs both protocol eras. Source and receipt remain local.
