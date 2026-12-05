# relocated-declaration-import-preserve-extern-qualification — Preserve bound extern alias on copied declaration imports

**row:** `relocated-declaration-import-preserve-extern-qualification` · **pri:** `Medium` · **size:** `M` · **verified:** `5cc460898a653065492ed2be36faa228c30e07ec`

## Anchors

- `src/RoslynMcp.Roslyn/Helpers/MovedDeclarationFileWriter.cs:91-101`
- `src/RoslynMcp.Roslyn/Helpers/MovedDeclarationFileWriter.cs:148-185`
- `src/RoslynMcp.Roslyn/Services/NamespaceRelocationService.cs`
- `tests/RoslynMcp.Tests/MovedDeclarationFileOwnershipIntegrationTests.cs`

## Acceptance

- [ ] Relocating a declaration that uses a namespace-local alias import such as `Q = Dep::P.Wrapper<int>` preserves its binding to the alias-only reference when the destination still has the bound extern alias. Exercise the same-file split where the extern survives and the alias operand contains no moved symbol.
- [ ] Sweep consumers of shared import qualification and verify existing independent refusal and apply contracts in both supported MCP protocol eras before shipping.

## Evidence

- L2, pre-existing, P1 / I5. The source file still has the extern declaration, but the writer qualifies the independently copied alias target with `FullyQualifiedFormat`, generating `global::P.Wrapper<int>` and losing the only available reference route. The valid namespace-relocation preview then fails compilation.
- Cold review of the relocation consumer lane confirmed the shared writer and affected call path at both `58e9ff21` and `e76e9a85`. Source-derived witness, no separate runtime fixture run for this row.
- `moved-declaration-preserve-extern-aliases` covers omission of extern directives in a new file. This witness starts with the extern intact and exercises the independent qualifier rewrite.
